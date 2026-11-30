using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SqlAsistente
{
    /// <summary>Dónde se está escribiendo un valor: WHERE Estado = '|  o  cli.Tipo IN ('A', '|</summary>
    internal sealed class ContextoValor
    {
        /// <summary>Alias o tabla antes del punto (cli en cli.Estado), o null.</summary>
        public string Calificador { get; set; }
        public string Columna { get; set; }
        /// <summary>Ya se abrió la comilla: el valor se completa y se cierra la comilla.</summary>
        public bool DentroDeComillas { get; set; }
        /// <summary>Ya hay una comilla de cierre después del cursor.</summary>
        public bool HayCierre { get; set; }
        /// <summary>Posición (en el texto analizado) donde empieza la columna.</summary>
        public int InicioExpresion { get; set; }

        private const string Ident = @"(?:\[[^\]]+\]|[A-Za-z_#@][\w#@$]*)";
        private const string Columna_ = @"(?<col>(?:" + Ident + @"\s*\.\s*)?" + Ident + @")";

        private static readonly Regex RegexComparacion = new Regex(
            Columna_ + @"\s*(?:=|<>|!=|\bLIKE\b)\s*(?<comilla>N?')?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RegexIn = new Regex(
            Columna_ + @"\s+(?:NOT\s+)?IN\s*\((?:\s*N?'[^']*'\s*,)*\s*(?<comilla>N?')?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <param name="previo">Texto antes de la palabra que se escribe (termina en la comilla, si la hay).</param>
        /// <param name="invocado">Ctrl+Espacio: también vale sin comilla (después de "= ").</param>
        public static ContextoValor Detectar(string previo, bool invocado)
        {
            if (string.IsNullOrEmpty(previo)) return null;
            // Solo se mira el final del texto (rápido aunque el documento sea grande).
            int desde = Math.Max(0, previo.Length - 2000);
            var cola = previo.Substring(desde);

            var m = RegexComparacion.Match(cola);
            if (!m.Success) m = RegexIn.Match(cola);
            if (!m.Success) return null;

            bool comilla = m.Groups["comilla"].Success;
            if (!comilla && !invocado) return null;

            var partes = ContextoSql.DividirNombre(m.Groups["col"].Value);
            if (partes.Count == 0) return null;
            var columna = partes[partes.Count - 1];
            if (columna.StartsWith("@")) return null; // variable, no columna

            return new ContextoValor
            {
                Columna = columna,
                Calificador = partes.Count >= 2 ? partes[partes.Count - 2] : null,
                DentroDeComillas = comilla,
                InicioExpresion = desde + m.Groups["col"].Index
            };
        }
    }

    /// <summary>Lee (y guarda por unos minutos) los valores distintos de una columna con pocos valores.</summary>
    internal static class ValoresColumna
    {
        private const int MaxValores = 50;
        private const int FilasMuestra = 200000;
        private static readonly TimeSpan Vigencia = TimeSpan.FromMinutes(10);

        private sealed class Entrada
        {
            public DateTime Leido;
            /// <summary>null = demasiados valores distintos (no se sugiere nada).</summary>
            public List<KeyValuePair<string, long>> Valores;
        }

        private static readonly ConcurrentDictionary<string, Entrada> cache =
            new ConcurrentDictionary<string, Entrada>(StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> TiposPermitidos = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "char", "varchar", "nchar", "nvarchar", "bit", "tinyint", "smallint", "int", "bigint", "sysname"
        };

        public static bool EsTipoTexto(string tipoBase) =>
            tipoBase != null && (tipoBase.EndsWith("char", StringComparison.OrdinalIgnoreCase)
                                 || tipoBase.Equals("sysname", StringComparison.OrdinalIgnoreCase));

        public static bool EsUnicode(string tipoBase) =>
            tipoBase != null && (tipoBase.StartsWith("n", StringComparison.OrdinalIgnoreCase)
                                 || tipoBase.Equals("sysname", StringComparison.OrdinalIgnoreCase));

        /// <summary>Busca la tabla y la columna a partir del contexto de la consulta.</summary>
        public static bool Resolver(ContextoValor cv, ContextoSql ctx, EsquemaBd esquema, out ObjetoBd tabla, out ColumnaBd columna)
        {
            tabla = null;
            columna = null;
            if (esquema == null) return false;

            foreach (var t in ctx.Tablas)
                if (t.Objeto == null) t.Objeto = esquema.Buscar(t.Esquema, t.Nombre);

            IEnumerable<TablaEnConsulta> candidatas = ctx.Tablas.Where(t => t.Objeto != null && t.Objeto.TieneColumnas);
            if (cv.Calificador != null)
            {
                candidatas = candidatas.Where(t =>
                    string.Equals(t.Alias, cv.Calificador, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(t.Nombre, cv.Calificador, StringComparison.OrdinalIgnoreCase));
            }

            foreach (var t in candidatas)
            {
                var c = t.Objeto.BuscarColumna(cv.Columna);
                if (c == null) continue;
                if (!TiposPermitidos.Contains(c.TipoBase) || (c.TipoDato ?? "").IndexOf("max", StringComparison.OrdinalIgnoreCase) >= 0)
                    return false; // fechas, decimales, textos largos: no tiene sentido listar valores
                tabla = t.Objeto;
                columna = c;
                return true;
            }
            return false;
        }

        /// <summary>Valores más frecuentes (máximo 50). null si la columna tiene demasiados valores distintos o falla.</summary>
        public static async Task<List<KeyValuePair<string, long>>> ObtenerAsync(InfoConexion conexion, ObjetoBd tabla,
            ColumnaBd columna, CancellationToken ct)
        {
            var clave = $"{conexion.Servidor}|{conexion.BaseDatos}|{tabla.Esquema}.{tabla.Nombre}|{columna.Nombre}";
            if (cache.TryGetValue(clave, out var entrada) && DateTime.Now - entrada.Leido < Vigencia)
                return entrada.Valores;

            var sql = $@"SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SET LOCK_TIMEOUT 2000;
SELECT TOP ({MaxValores + 1}) x.v, COUNT_BIG(*) AS n
FROM (SELECT TOP ({FilasMuestra}) {Identificadores.Citar(columna.Nombre)} AS v FROM {tabla.NombreCompleto}) AS x
WHERE x.v IS NOT NULL
GROUP BY x.v
ORDER BY n DESC, x.v;";

            List<KeyValuePair<string, long>> valores = null;
            try
            {
                var datos = await ConsultasBd.TablaAsync(conexion, sql, timeoutSegundos: 4, ct: ct).ConfigureAwait(false);
                if (datos.Rows.Count <= MaxValores)
                {
                    valores = datos.Rows.Cast<DataRow>()
                        .Select(f => new KeyValuePair<string, long>(Texto(f[0]), Convert.ToInt64(f[1])))
                        .ToList();
                }
            }
            catch (OperationCanceledException)
            {
                return null; // no se guarda: se reintenta la próxima vez
            }
            catch (Exception ex)
            {
                Registro.Info($"No se pudieron leer los valores de {tabla.Nombre}.{columna.Nombre}: {ex.Message}");
            }

            cache[clave] = new Entrada { Leido = DateTime.Now, Valores = valores };
            return valores;
        }

        private static string Texto(object valor)
        {
            if (valor is bool b) return b ? "1" : "0";
            return Convert.ToString(valor, System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Convierte los valores en sugerencias, con o sin comillas según el contexto.</summary>
        public static List<Sugerencia> Sugerencias(ContextoValor cv, ColumnaBd columna, List<KeyValuePair<string, long>> valores)
        {
            var lista = new List<Sugerencia>();
            bool texto = EsTipoTexto(columna.TipoBase);
            int i = 0;
            foreach (var par in valores)
            {
                var valor = par.Key ?? "";
                var escapado = valor.Replace("'", "''");
                string insertar;
                if (cv.DentroDeComillas)
                    insertar = escapado + (cv.HayCierre ? "" : "'");
                else if (texto)
                    insertar = (EsUnicode(columna.TipoBase) ? "N'" : "'") + escapado + "'";
                else
                    insertar = valor;

                lista.Add(new Sugerencia
                {
                    Texto = valor.Length == 0 ? "(vacío)" : valor,
                    Sufijo = par.Value == 1 ? "1 fila" : par.Value.ToString("N0") + " filas",
                    Insertar = insertar,
                    Filtro = valor.Length == 0 ? "(vacío)" : valor,
                    Orden = "0" + (i++).ToString("D3"), // los más usados primero
                    Tipo = TipoSugerencia.Valor,
                    Descripcion = $"Valor de {columna.Nombre} ({columna.TipoDato})\n{par.Value:N0} filas en la muestra"
                });
            }
            return lista;
        }
    }
}
