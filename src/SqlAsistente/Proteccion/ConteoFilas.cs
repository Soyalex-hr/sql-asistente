using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlAsistente
{
    /// <summary>Un UPDATE o DELETE encontrado en la consulta que se va a ejecutar.</summary>
    internal sealed class Modificacion
    {
        /// <summary>"UPDATE" o "DELETE".</summary>
        public string Tipo { get; set; }
        public string Tabla { get; set; }
        /// <summary>Línea (empezando en 1) dentro del texto analizado.</summary>
        public int Linea { get; set; }
        public string BaseDatos { get; set; }
        /// <summary>Consulta SELECT COUNT_BIG(*) equivalente, o null si no se puede armar.</summary>
        public string ConsultaConteo { get; set; }
        public bool TieneTop { get; set; }

        /// <summary>Resultado del conteo (null si no se pudo contar).</summary>
        public long? Filas { get; set; }
        /// <summary>Motivo por el que no se pudo contar.</summary>
        public string Problema { get; set; }
    }

    /// <summary>
    /// Busca los UPDATE y DELETE de una consulta y cuenta cuántas filas afectarían,
    /// ejecutando un SELECT COUNT con el mismo FROM y WHERE (nunca modifica nada).
    /// </summary>
    internal static class ConteoFilas
    {
        private const int MaxSentencias = 10;
        private const int SegundosPorConteo = 10;

        public static List<Modificacion> Buscar(string sql)
        {
            var resultado = new List<Modificacion>();
            if (string.IsNullOrWhiteSpace(sql)) return resultado;

            var script = FormateadorSql.Analizar(sql, out IList<ParseError> errores);
            if (script == null || (errores != null && errores.Count > 0))
                return resultado; // con errores de sintaxis SSMS no ejecutará nada

            string baseActual = null;
            foreach (var lote in script.Batches)
            {
                var recolector = new Recolector(sql, baseActual);
                lote.Accept(recolector);
                baseActual = recolector.BaseDatos;
                resultado.AddRange(recolector.Encontradas);
                if (resultado.Count >= MaxSentencias) break;
            }
            return resultado.Take(MaxSentencias).ToList();
        }

        /// <summary>Ejecuta los conteos (en paralelo como máximo de a uno, para no cargar el servidor).</summary>
        public static async Task ContarAsync(InfoConexion conexion, IEnumerable<Modificacion> modificaciones, CancellationToken ct)
        {
            foreach (var m in modificaciones)
            {
                if (ct.IsCancellationRequested)
                {
                    m.Problema = "se canceló";
                    continue;
                }
                if (m.ConsultaConteo == null)
                {
                    if (m.Problema == null) m.Problema = "no se puede calcular";
                    continue;
                }

                try
                {
                    var valor = await ConsultasBd.EscalarAsync(conexion, m.ConsultaConteo, baseDatos: m.BaseDatos,
                        ct: ct, timeoutSegundos: SegundosPorConteo).ConfigureAwait(false);
                    m.Filas = valor == null ? 0 : Convert.ToInt64(valor);
                }
                catch (OperationCanceledException)
                {
                    m.Problema = "tardó demasiado";
                }
                catch (Exception ex)
                {
                    m.Problema = MotivoLegible(ex);
                }
            }
        }

        private static string MotivoLegible(Exception ex)
        {
            var mensaje = ex.Message ?? "";
            if (mensaje.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0
                || mensaje.IndexOf("tiempo de espera", StringComparison.OrdinalIgnoreCase) >= 0)
                return "tardó demasiado";
            if (mensaje.IndexOf("#", StringComparison.Ordinal) >= 0)
                return "usa tablas temporales";
            if (mensaje.IndexOf("@", StringComparison.Ordinal) >= 0)
                return "usa variables que no se pudieron calcular";
            var corto = mensaje.Split('\n')[0].Trim();
            return corto.Length > 90 ? corto.Substring(0, 90) + "..." : corto;
        }

        /// <summary>Recorre un lote y arma el conteo de cada UPDATE / DELETE.</summary>
        private sealed class Recolector : TSqlFragmentVisitor
        {
            private readonly string sql;
            /// <summary>DECLARE y SET de variables vistos antes (se repiten antes del COUNT).</summary>
            private readonly List<string> variables = new List<string>();

            public List<Modificacion> Encontradas { get; } = new List<Modificacion>();
            public string BaseDatos { get; private set; }

            public Recolector(string sql, string baseDatos)
            {
                this.sql = sql;
                BaseDatos = baseDatos;
            }

            private string Texto(TSqlFragment f) =>
                f == null || f.StartOffset < 0 ? "" : sql.Substring(f.StartOffset, f.FragmentLength);

            // El código dentro de CREATE/ALTER PROCEDURE, FUNCTION o TRIGGER no se ejecuta ahora: se ignora.
            public override void ExplicitVisit(CreateProcedureStatement node) { }
            public override void ExplicitVisit(AlterProcedureStatement node) { }
            public override void ExplicitVisit(CreateOrAlterProcedureStatement node) { }
            public override void ExplicitVisit(CreateFunctionStatement node) { }
            public override void ExplicitVisit(AlterFunctionStatement node) { }
            public override void ExplicitVisit(CreateOrAlterFunctionStatement node) { }
            public override void ExplicitVisit(CreateTriggerStatement node) { }
            public override void ExplicitVisit(AlterTriggerStatement node) { }
            public override void ExplicitVisit(CreateOrAlterTriggerStatement node) { }

            public override void Visit(UseStatement node)
            {
                if (node.DatabaseName != null) BaseDatos = node.DatabaseName.Value;
            }

            public override void Visit(DeclareVariableStatement node) => variables.Add(Texto(node));

            public override void Visit(SetVariableStatement node) => variables.Add(Texto(node));

            public override void Visit(UpdateStatement node)
            {
                var spec = node.UpdateSpecification;
                if (spec == null) return;
                Agregar("UPDATE", node, spec.Target, spec.FromClause, spec.WhereClause, spec.TopRowFilter);
            }

            public override void Visit(DeleteStatement node)
            {
                var spec = node.DeleteSpecification;
                if (spec == null) return;
                Agregar("DELETE", node, spec.Target, spec.FromClause, spec.WhereClause, spec.TopRowFilter);
            }

            private void Agregar(string tipo, DataModificationStatement sentencia, TableReference destino,
                FromClause from, WhereClause where, TopRowFilter top)
            {
                var tabla = Texto(destino).Trim();
                var m = new Modificacion
                {
                    Tipo = tipo,
                    Tabla = tabla.Length > 60 ? tabla.Substring(0, 60) + "..." : tabla,
                    Linea = sentencia.StartLine,
                    BaseDatos = BaseDatos,
                    TieneTop = top != null
                };
                Encontradas.Add(m);

                if (where?.Cursor != null)
                {
                    m.Problema = "usa WHERE CURRENT OF (cursor)";
                    return;
                }
                if (tabla.StartsWith("@") || (from == null && tabla.StartsWith("#")))
                {
                    m.Problema = "es una tabla temporal o variable";
                    return;
                }

                var sb = new StringBuilder();
                sb.AppendLine("SET NOCOUNT ON;");
                sb.AppendLine("SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;"); // no bloquear ni esperar bloqueos
                foreach (var v in variables) sb.AppendLine(v.TrimEnd().TrimEnd(';') + ";");

                var cte = sentencia.WithCtesAndXmlNamespaces;
                if (cte != null) sb.Append(Texto(cte)).Append(' ');

                sb.Append("SELECT COUNT_BIG(*) ");
                sb.Append(from != null ? Texto(from) : "FROM " + tabla);
                if (where != null) sb.Append(' ').Append(Texto(where));
                sb.Append(';');

                m.ConsultaConteo = sb.ToString();
            }
        }

        /// <summary>Texto para el cuadro de confirmación.</summary>
        public static string Describir(Modificacion m, int lineaBase)
        {
            var linea = $"Línea {m.Linea + lineaBase}: {m.Tipo} {m.Tabla}";
            if (m.Filas.HasValue)
            {
                var filas = m.Filas.Value == 1 ? "1 fila" : m.Filas.Value.ToString("N0") + " filas";
                return $"{linea}  →  {filas}" + (m.TieneTop ? " (antes del TOP)" : "");
            }
            return $"{linea}  →  no se pudo contar ({m.Problema})";
        }
    }
}
