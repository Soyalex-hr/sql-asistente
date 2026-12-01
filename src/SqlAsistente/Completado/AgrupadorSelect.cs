using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SqlAsistente
{
    /// <summary>
    /// GROUP BY automático: toma las columnas del SELECT que no son funciones de agregado
    /// (SUM, COUNT, MAX...) y les quita el alias.
    /// <code>
    /// SELECT c.Nombre, YEAR(f.Fecha) AS Anio, SUM(f.Total) AS Total ... GROUP BY |
    ///   →  c.Nombre, YEAR(f.Fecha)
    /// </code>
    /// </summary>
    internal static class AgrupadorSelect
    {
        private static readonly Regex RegexGroupBy = new Regex(@"\bGROUP\s+BY\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RegexAgregado = new Regex(
            @"\b(SUM|COUNT|COUNT_BIG|AVG|MIN|MAX|STRING_AGG|STDEV|STDEVP|VAR|VARP|GROUPING|GROUPING_ID|CHECKSUM_AGG|APPROX_COUNT_DISTINCT)\s*\(",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RegexOver = new Regex(@"\bOVER\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RegexLiteral = new Regex(@"^(N?'.*'|[-+]?\d+(\.\d+)?|NULL|@\w+)$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex RegexInicioLista = new Regex(
            @"^\s*(?:(?:DISTINCT|ALL)\s+)?(?:TOP\s*(?:\(\s*[^)]*\)|\d+)(?:\s+PERCENT)?(?:\s+WITH\s+TIES)?\s+)?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private const string IdentSimple = @"(?:\[[^\]]+\]|[A-Za-z_][\w]*)";

        /// <summary>alias = expresión</summary>
        private static readonly Regex RegexAliasIgual = new Regex(@"^(?<alias>" + IdentSimple + @"|'[^']*')\s*=(?!=)\s*(?<expr>.+)$",
            RegexOptions.Singleline | RegexOptions.Compiled);

        /// <summary>expresión AS alias</summary>
        private static readonly Regex RegexAliasAs = new Regex(@"^(?<expr>.+?)\s+AS\s+(?<alias>" + IdentSimple + @"|'[^']*'|""[^""]*"")$",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        /// <summary>expresión alias (sin AS)</summary>
        private static readonly Regex RegexAliasSuelto = new Regex(@"^(?<expr>.+?[\w\]\)])\s+(?<alias>" + IdentSimple + @")$",
            RegexOptions.Singleline | RegexOptions.Compiled);

        /// <param name="original">Texto del lote tal como está escrito.</param>
        /// <param name="limpio">El mismo texto con comentarios y cadenas reemplazados por espacios (mismas posiciones).</param>
        /// <param name="cursor">Posición donde se escribe.</param>
        /// <returns>Expresiones para el GROUP BY que todavía no están escritas (vacío si no aplica).</returns>
        public static List<string> Calcular(string original, string limpio, int cursor)
        {
            var resultado = new List<string>();
            cursor = Math.Min(cursor, limpio.Length);

            // 1. El GROUP BY donde está el cursor.
            Match grupo = null;
            foreach (Match m in RegexGroupBy.Matches(limpio))
            {
                if (m.Index >= cursor) break;
                grupo = m;
            }
            if (grupo == null) return resultado;

            // 2. Su SELECT: hacia atrás, al mismo nivel de paréntesis.
            int inicioSelect = BuscarSelectHaciaAtras(limpio, grupo.Index);
            if (inicioSelect < 0) return resultado;
            int inicioLista = inicioSelect + "SELECT".Length;

            // 3. Hasta el FROM del mismo nivel (o hasta el GROUP BY si no hay FROM).
            int finLista = BuscarPalabraMismoNivel(limpio, inicioLista, grupo.Index, "FROM");
            if (finLista < 0) finLista = grupo.Index;

            // Se salta DISTINCT / TOP (n).
            var prefijo = RegexInicioLista.Match(limpio.Substring(inicioLista, finLista - inicioLista));
            inicioLista += prefijo.Length;

            var yaEscritas = new HashSet<string>(
                DividirPorComas(original, limpio, grupo.Index + grupo.Length, cursor).Select(Normalizar),
                StringComparer.OrdinalIgnoreCase);

            var vistas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in DividirPorComas(original, limpio, inicioLista, finLista))
            {
                var expresion = SinAlias(item);
                if (expresion == null) continue;
                var clave = Normalizar(expresion);
                if (yaEscritas.Contains(clave) || !vistas.Add(clave)) continue;
                resultado.Add(expresion);
            }
            return resultado;
        }

        /// <summary>Quita el alias y descarta lo que no va en el GROUP BY (agregados, *, literales).</summary>
        internal static string SinAlias(string item)
        {
            var sinComentarios = Regex.Replace(item ?? "", @"--[^\n]*|/\*.*?\*/", " ", RegexOptions.Singleline);
            var texto = Regex.Replace(sinComentarios, @"\s+", " ").Trim();
            if (texto.Length == 0 || texto == "*" || texto.EndsWith(".*")) return null;

            var limpio = ContextoSql.Limpiar(texto);
            if (RegexAgregado.IsMatch(limpio) || RegexOver.IsMatch(limpio)) return null;

            Match m;
            if ((m = RegexAliasIgual.Match(texto)).Success && !texto.StartsWith("@"))
                texto = m.Groups["expr"].Value.Trim();
            else if ((m = RegexAliasAs.Match(texto)).Success)
                texto = m.Groups["expr"].Value.Trim();
            else if ((m = RegexAliasSuelto.Match(texto)).Success
                     && !PalabrasSql.Reservadas.Contains(Identificadores.Limpiar(m.Groups["alias"].Value))
                     && !TerminaEnPalabraReservada(m.Groups["expr"].Value))
                texto = m.Groups["expr"].Value.Trim();

            if (RegexLiteral.IsMatch(texto)) return null;
            return texto;
        }

        private static bool TerminaEnPalabraReservada(string expresion)
        {
            var ultima = Regex.Match(expresion, @"(\w+)\s*$");
            return ultima.Success && PalabrasSql.Reservadas.Contains(ultima.Groups[1].Value)
                   && !ultima.Groups[1].Value.Equals("END", StringComparison.OrdinalIgnoreCase);
        }

        private static string Normalizar(string expresion) =>
            Regex.Replace(expresion ?? "", @"[\s\[\]]+", "").ToUpperInvariant();

        private static int BuscarSelectHaciaAtras(string limpio, int desde)
        {
            int nivel = 0;
            for (int i = desde - 1; i >= 0; i--)
            {
                char c = limpio[i];
                if (c == ')') nivel++;
                else if (c == '(')
                {
                    if (nivel == 0) return -1; // el GROUP BY está dentro de una subconsulta sin SELECT antes
                    nivel--;
                }
                else if (nivel == 0 && EsPalabraEn(limpio, i, "SELECT"))
                {
                    return i;
                }
            }
            return -1;
        }

        private static int BuscarPalabraMismoNivel(string limpio, int desde, int hasta, string palabra)
        {
            int nivel = 0;
            for (int i = desde; i < hasta; i++)
            {
                char c = limpio[i];
                if (c == '(') nivel++;
                else if (c == ')') nivel--;
                else if (nivel == 0 && EsPalabraEn(limpio, i, palabra)) return i;
            }
            return -1;
        }

        private static bool EsPalabraEn(string texto, int i, string palabra)
        {
            if (i + palabra.Length > texto.Length) return false;
            if (string.Compare(texto, i, palabra, 0, palabra.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
            bool antesOk = i == 0 || !EsLetra(texto[i - 1]);
            bool despuesOk = i + palabra.Length == texto.Length || !EsLetra(texto[i + palabra.Length]);
            return antesOk && despuesOk;
        }

        private static bool EsLetra(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '@' || c == '#' || c == '.';

        /// <summary>Divide [desde, hasta) por las comas del primer nivel y devuelve el texto original de cada parte.</summary>
        private static IEnumerable<string> DividirPorComas(string original, string limpio, int desde, int hasta)
        {
            int nivel = 0, inicio = desde;
            for (int i = desde; i < hasta; i++)
            {
                char c = limpio[i];
                if (c == '(') nivel++;
                else if (c == ')') nivel--;
                else if (c == ',' && nivel == 0)
                {
                    yield return original.Substring(inicio, i - inicio);
                    inicio = i + 1;
                }
            }
            if (hasta > inicio) yield return original.Substring(inicio, hasta - inicio);
        }
    }
}
