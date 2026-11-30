using System;
using System.Collections.Concurrent;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace SqlAsistente
{
    /// <summary>Primeras filas de una tabla o vista, para mostrarlas al pasar el mouse.</summary>
    internal static class VistaPrevia
    {
        public const int Filas = 10;
        private const int MaxColumnas = 15;
        private const int MaxCaracteres = 40;
        private static readonly TimeSpan Vigencia = TimeSpan.FromSeconds(60);

        private static readonly ConcurrentDictionary<string, Tuple<DateTime, DataTable>> cache =
            new ConcurrentDictionary<string, Tuple<DateTime, DataTable>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Lee las primeras filas sin bloquear la tabla. Devuelve null si falla o tarda más de 4 segundos.</summary>
        public static async Task<DataTable> LeerAsync(InfoConexion conexion, ObjetoBd objeto, CancellationToken ct)
        {
            var clave = $"{conexion.Servidor}|{conexion.BaseDatos}|{objeto.Esquema}.{objeto.Nombre}";
            if (cache.TryGetValue(clave, out var guardado) && DateTime.Now - guardado.Item1 < Vigencia)
                return guardado.Item2;

            var columnas = objeto.Columnas.OrderBy(c => c.Orden).Take(MaxColumnas)
                .Select(c => Identificadores.Citar(c.Nombre)).ToList();
            var lista = columnas.Count > 0 ? string.Join(", ", columnas) : "*";

            var sql = $@"SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SET LOCK_TIMEOUT 2000;
SELECT TOP ({Filas}) {lista} FROM {objeto.NombreCompleto};";

            using (var limite = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                limite.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    var datos = await ConsultasBd.TablaAsync(conexion, sql, maxFilas: Filas, timeoutSegundos: 4, ct: limite.Token)
                        .ConfigureAwait(false);
                    cache[clave] = Tuple.Create(DateTime.Now, datos);
                    return datos;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Registro.Info($"Vista previa de {objeto.Nombre}: {ex.Message}");
                    return null;
                }
            }
        }

        /// <summary>Arma el contenido del cuadro: descripción + tabla con las filas. Debe llamarse en el hilo de la interfaz.</summary>
        public static UIElement Crear(string descripcion, DataTable datos, int totalColumnas)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var panel = new StackPanel { MaxWidth = 1100 };
            panel.Children.Add(Texto(descripcion, false));

            if (datos == null)
            {
                panel.Children.Add(Texto("\n(No se pudo leer la vista previa de datos.)", false, gris: true));
                return panel;
            }

            var titulo = datos.Rows.Count == 0
                ? "\nLa tabla está vacía."
                : $"\nPrimeras {datos.Rows.Count} filas" + (totalColumnas > MaxColumnas ? $" (primeras {MaxColumnas} columnas):" : ":");
            panel.Children.Add(Texto(titulo, true));
            if (datos.Rows.Count == 0) return panel;

            var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            int nCols = datos.Columns.Count;
            for (int c = 0; c < nCols; c++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (int f = 0; f <= datos.Rows.Count; f++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            for (int c = 0; c < nCols; c++)
                Celda(grid, 0, c, datos.Columns[c].Caption, encabezado: true);

            for (int f = 0; f < datos.Rows.Count; f++)
                for (int c = 0; c < nCols; c++)
                    Celda(grid, f + 1, c, Valor(datos.Rows[f][c]), encabezado: false);

            panel.Children.Add(new ScrollViewer
            {
                Content = grid,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            });
            return panel;
        }

        private static string Valor(object v)
        {
            if (v == null || v == DBNull.Value) return "NULL";
            if (v is byte[] bytes) return "0x" + BitConverter.ToString(bytes.Take(8).ToArray()).Replace("-", "") + (bytes.Length > 8 ? "..." : "");
            if (v is DateTime d) return d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd") : d.ToString("yyyy-MM-dd HH:mm:ss");
            var s = Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "";
            s = s.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
            return s.Length > MaxCaracteres ? s.Substring(0, MaxCaracteres) + "…" : s;
        }

        private static void Celda(Grid grid, int fila, int columna, string texto, bool encabezado)
        {
            var tb = new TextBlock
            {
                Text = texto,
                FontFamily = Ui.Monoespaciada,
                FontSize = 12,
                Margin = new Thickness(0, 1, 14, 1),
                FontWeight = encabezado ? FontWeights.Bold : FontWeights.Normal
            };
            tb.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolTipTextBrushKey);
            if (!encabezado && texto == "NULL") tb.Opacity = 0.55;
            Grid.SetRow(tb, fila);
            Grid.SetColumn(tb, columna);
            grid.Children.Add(tb);
        }

        private static TextBlock Texto(string texto, bool negrita, bool gris = false)
        {
            var tb = new TextBlock
            {
                Text = texto,
                TextWrapping = TextWrapping.Wrap,
                FontWeight = negrita ? FontWeights.Bold : FontWeights.Normal
            };
            tb.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolTipTextBrushKey);
            if (gris) tb.Opacity = 0.65;
            return tb;
        }
    }
}
