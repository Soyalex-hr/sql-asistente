using System;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;

namespace SqlAsistente
{
    /// <summary>Qué hacer con la transacción al ejecutar UPDATE / DELETE.</summary>
    public enum ModoTransaccion
    {
        /// <summary>Preguntar en cada ejecución (con transacción es la opción marcada).</summary>
        Preguntar,
        /// <summary>Siempre ejecutar dentro de una transacción.</summary>
        Siempre,
        /// <summary>Nunca agregar la transacción.</summary>
        Nunca
    }

    /// <summary>
    /// Ejecuta UPDATE / DELETE dentro de BEGIN TRANSACTION sin cambiar tu script:
    /// la línea se agrega justo antes de ejecutar y se quita apenas SSMS toma el texto.
    /// Después puedes confirmar (COMMIT) o deshacer (ROLLBACK).
    /// </summary>
    internal static class Transaccion
    {
        private const string Inicio = "BEGIN TRANSACTION; -- SQL Asistente\r\n";

        /// <summary>Línea agregada antes de ejecutar (se quita en QuitarPendiente).</summary>
        private static ITrackingSpan pendiente;
        private static ITextBuffer bufferPendiente;

        /// <summary>¿El texto ya maneja su propia transacción?</summary>
        public static bool TieneTransaccionPropia(string sql)
        {
            var limpio = ContextoSql.Limpiar(sql ?? "");
            return System.Text.RegularExpressions.Regex.IsMatch(limpio, @"\bBEGIN\s+(TRAN|TRANSACTION|DISTRIBUTED)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        /// <summary>Agrega BEGIN TRANSACTION antes del texto que se va a ejecutar.</summary>
        public static void Agregar(ITextView vista, SnapshotSpan span, bool haySeleccion)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var buffer = vista.TextBuffer;
            int inicio = span.Start.Position;

            var snapshot = EditorHelperInsertar(buffer, inicio, Inicio);
            pendiente = snapshot.CreateTrackingSpan(new Span(inicio, Inicio.Length), SpanTrackingMode.EdgeExclusive);
            bufferPendiente = buffer;

            if (haySeleccion)
            {
                // La selección debe incluir la línea nueva para que SSMS la ejecute.
                int fin = span.End.Position + Inicio.Length;
                vista.Selection.Select(new SnapshotSpan(snapshot, inicio, fin - inicio), false);
            }
        }

        private static ITextSnapshot EditorHelperInsertar(ITextBuffer buffer, int posicion, string texto)
        {
            using (var edicion = buffer.CreateEdit())
            {
                edicion.Insert(posicion, texto);
                return edicion.Apply();
            }
        }

        /// <summary>Quita la línea BEGIN TRANSACTION agregada (después de que SSMS tomó el texto).</summary>
        public static bool QuitarPendiente()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (pendiente == null || bufferPendiente == null) return false;
            try
            {
                var snapshot = bufferPendiente.CurrentSnapshot;
                var span = pendiente.GetSpan(snapshot);
                if (span.Length == Inicio.Length && span.GetText() == Inicio)
                {
                    using (var edicion = bufferPendiente.CreateEdit())
                    {
                        edicion.Delete(span);
                        edicion.Apply();
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                Registro.Error("Quitar BEGIN TRANSACTION", ex);
                return false;
            }
            finally
            {
                pendiente = null;
                bufferPendiente = null;
            }
        }

        public static bool HayPendiente => pendiente != null;

        /// <summary>Ejecuta COMMIT o ROLLBACK en la ventana indicada (o la activa).</summary>
        public static bool Terminar(ITextView vista, bool confirmar)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (vista == null || vista.IsClosed)
            {
                EditorHelper.Mensaje("La ventana de la consulta ya está cerrada.\n\nSi la cerraste, SSMS te preguntó si confirmar o " +
                    "deshacer la transacción.", OLEMSGICON.OLEMSGICON_WARNING);
                return false;
            }

            // Query.Execute actúa sobre la ventana activa: se activa la de la consulta.
            (vista as IWpfTextView)?.VisualElement.Focus();
            if (EditorHelper.ObtenerVistaActiva() != vista)
            {
                EditorHelper.Mensaje("Haz clic en la pestaña de la consulta donde ejecutaste los cambios y vuelve a presionar el botón.",
                    OLEMSGICON.OLEMSGICON_WARNING);
                return false;
            }

            var sentencia = confirmar
                ? "IF @@TRANCOUNT > 0 COMMIT TRANSACTION; -- SQL Asistente"
                : "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION; -- SQL Asistente";

            var buffer = vista.TextBuffer;
            var anterior = vista.Selection.IsEmpty ? (SnapshotSpan?)null : vista.Selection.StreamSelectionSpan.SnapshotSpan;
            var caret = vista.Caret.Position.BufferPosition;

            // Se agrega al final, se ejecuta solo esa línea y se quita.
            var snapshot = buffer.CurrentSnapshot;
            var prefijo = snapshot.Length > 0 ? "\r\n" : "";
            int inicio = snapshot.Length;
            var nuevo = EditorHelperInsertar(buffer, inicio, prefijo + sentencia);
            var agregado = nuevo.CreateTrackingSpan(new Span(inicio, prefijo.Length + sentencia.Length), SpanTrackingMode.EdgeExclusive);
            vista.Selection.Select(new SnapshotSpan(nuevo, inicio + prefijo.Length, sentencia.Length), false);

            bool ok = true;
            try
            {
                var dte = ServiceProvider.GlobalProvider.GetService(typeof(EnvDTE.DTE)) as DTE2;
                dte?.ExecuteCommand("Query.Execute");
            }
            catch (Exception ex)
            {
                ok = false;
                EditorHelper.Mensaje("No se pudo ejecutar: " + ex.Message, OLEMSGICON.OLEMSGICON_WARNING);
            }
            finally
            {
                var actual = buffer.CurrentSnapshot;
                var span = agregado.GetSpan(actual);
                using (var edicion = buffer.CreateEdit())
                {
                    edicion.Delete(span);
                    edicion.Apply();
                }
                vista.Selection.Clear();
                var ahora = buffer.CurrentSnapshot;
                if (anterior.HasValue)
                    vista.Selection.Select(anterior.Value.TranslateTo(ahora, SpanTrackingMode.EdgeExclusive), false);
                vista.Caret.MoveTo(caret.TranslateTo(ahora, PointTrackingMode.Positive));
            }

            if (ok)
                EditorHelper.Estado(confirmar
                    ? "SQL Asistente: cambios CONFIRMADOS (COMMIT)."
                    : "SQL Asistente: cambios DESHECHOS (ROLLBACK).");
            return ok;
        }
    }
}
