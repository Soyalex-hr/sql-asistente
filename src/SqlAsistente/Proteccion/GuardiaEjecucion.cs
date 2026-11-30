using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Text;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;

namespace SqlAsistente
{
    /// <summary>
    /// Se engancha al comando Ejecutar (F5) de SSMS:
    /// guarda el historial, analiza el código y pide confirmación ante sentencias peligrosas.
    /// </summary>
    internal static class GuardiaEjecucion
    {
        // Hay que guardar la referencia: si no, el recolector de basura elimina el evento.
        private static CommandEvents eventos;

        public static void Inicializar()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var dte = ServiceProvider.GlobalProvider.GetService(typeof(DTE)) as DTE2;
            if (dte == null) return;

            Command comando = null;
            foreach (var nombre in new[] { "Query.Execute", "Consulta.Ejecutar" })
            {
                try
                {
                    comando = dte.Commands.Item(nombre);
                    if (comando != null) break;
                }
                catch
                {
                    // el comando no existe con ese nombre
                }
            }

            if (comando == null)
            {
                Registro.Info("No se encontró el comando Query.Execute: la protección al ejecutar queda desactivada.");
                return;
            }

            eventos = dte.Events.get_CommandEvents(comando.Guid, comando.ID);
            eventos.BeforeExecute += AntesDeEjecutar;
            eventos.AfterExecute += DespuesDeEjecutar;
        }

        /// <summary>Datos de la ejecución en curso que necesita DespuesDeEjecutar.</summary>
        private static IWpfTextView vistaEnTransaccion;
        private static string resumenTransaccion;

        private static void AntesDeEjecutar(string guid, int id, object customIn, object customOut, ref bool cancelar)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            vistaEnTransaccion = null;
            try
            {
                var op = Opciones.O;
                var vista = EditorHelper.ObtenerVistaActiva();
                if (vista == null) return;

                var span = EditorHelper.SeleccionODocumento(vista, out bool haySeleccion);
                var sql = span.GetText();
                if (string.IsNullOrWhiteSpace(sql)) return;
                int lineaBase = span.Start.GetContainingLine().LineNumber;
                var conexion = ConexionSsms.ObtenerActual(vista);

                if (op.GuardarHistorial)
                    HistorialConsultas.Guardar(sql, conexion);

                var resultado = AnalizadorSql.Analizar(sql, op);
                if (op.AnalizarAlEjecutar && !resultado.ErrorDeSintaxis)
                    ListaErrores.Mostrar(resultado, vista, lineaBase, traerAlFrente: false);

                var peligrosas = op.ConfirmarPeligrosas
                    ? resultado.Hallazgos.Where(h => h.EsPeligrosa).ToList()
                    : new List<Hallazgo>();

                // UPDATE / DELETE: cuántas filas afectarían y si van dentro de una transacción.
                var modificaciones = ConteoFilas.Buscar(sql);
                bool propia = Transaccion.TieneTransaccionPropia(sql);
                bool ofrecerTransaccion = modificaciones.Count > 0 && !propia && op.Transaccion != ModoTransaccion.Nunca;

                if (modificaciones.Count > 0 && op.ContarFilas && conexion != null)
                    Contar(conexion, modificaciones);

                long total = modificaciones.Where(m => m.Filas.HasValue).Sum(m => m.Filas.Value);
                bool algunaSinContar = op.ContarFilas && modificaciones.Any(m => !m.Filas.HasValue);
                bool preguntarPorFilas = op.ContarFilas && modificaciones.Count > 0
                                         && (total >= Math.Max(1, op.MinimoFilasConfirmar) || algunaSinContar);
                bool preguntarPorTransaccion = ofrecerTransaccion && op.Transaccion == ModoTransaccion.Preguntar;

                if (peligrosas.Count == 0 && !preguntarPorFilas && !preguntarPorTransaccion)
                {
                    if (ofrecerTransaccion && op.Transaccion == ModoTransaccion.Siempre)
                        PrepararTransaccion(vista, span, haySeleccion, conexion, modificaciones);
                    return;
                }

                var texto = ArmarMensaje(peligrosas, modificaciones, lineaBase, conexion, propia, op);
                string[] botones = ofrecerTransaccion
                    ? (op.Transaccion == ModoTransaccion.Siempre
                        ? new[] { "Ejecutar con transacción" }
                        : new[] { "Ejecutar con transacción", "Ejecutar sin transacción" })
                    : new[] { "Ejecutar" };

                int eleccion = Dialogo.Elegir("Confirmar ejecución", texto, botones);
                if (eleccion < 0)
                {
                    cancelar = true;
                    EditorHelper.Estado("SQL Asistente: ejecución cancelada.");
                    return;
                }

                if (ofrecerTransaccion && eleccion == 0)
                    PrepararTransaccion(vista, span, haySeleccion, conexion, modificaciones);
            }
            catch (Exception ex)
            {
                // Nunca bloquear la ejecución por un error del complemento.
                Registro.Error("Error en la protección al ejecutar", ex);
            }
        }

        private static void PrepararTransaccion(IWpfTextView vista, SnapshotSpan span, bool haySeleccion,
            InfoConexion conexion, List<Modificacion> modificaciones)
        {
            Transaccion.Agregar(vista, span, haySeleccion);
            vistaEnTransaccion = vista;

            var contadas = modificaciones.Where(m => m.Filas.HasValue).ToList();
            var filas = contadas.Count > 0 ? $"Filas calculadas antes de ejecutar: {contadas.Sum(m => m.Filas.Value):N0}." : "";
            var donde = conexion != null ? $"{conexion.Servidor} · {conexion.BaseDatos}" : "";
            resumenTransaccion = string.Join("\n", new[] { donde, filas }.Where(x => x.Length > 0));
        }

        /// <summary>Se ejecuta cuando SSMS ya tomó el texto: se quita el BEGIN TRANSACTION agregado.</summary>
        private static void DespuesDeEjecutar(string guid, int id, object customIn, object customOut)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (!Transaccion.HayPendiente) return;
                Transaccion.QuitarPendiente();
                if (vistaEnTransaccion != null)
                {
                    VentanaTransaccion.Mostrar(vistaEnTransaccion, resumenTransaccion);
                    EditorHelper.Estado("SQL Asistente: transacción ABIERTA. Confirma (COMMIT) o deshaz (ROLLBACK) los cambios.");
                }
            }
            catch (Exception ex)
            {
                Registro.Error("Después de ejecutar", ex);
            }
            finally
            {
                vistaEnTransaccion = null;
            }
        }

        /// <summary>Cuenta las filas con un tiempo máximo (la ventana espera mientras tanto).</summary>
        private static void Contar(InfoConexion conexion, List<Modificacion> modificaciones)
        {
            EditorHelper.Estado("SQL Asistente: contando las filas que se van a modificar...");
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                ThreadHelper.JoinableTaskFactory.Run(() => ConteoFilas.ContarAsync(conexion, modificaciones, cts.Token));
            }
            EditorHelper.Estado("");
        }

        private static string ArmarMensaje(List<Hallazgo> peligrosas, List<Modificacion> modificaciones, int lineaBase,
            InfoConexion conexion, bool transaccionPropia, PaginaOpciones op)
        {
            var sb = new StringBuilder();
            if (peligrosas.Count > 0)
            {
                sb.AppendLine("⚠ Esta consulta tiene sentencias peligrosas:");
                foreach (var h in peligrosas.Take(8))
                    sb.AppendLine($"  • Línea {h.Linea + lineaBase}: {h.Mensaje}");
                if (peligrosas.Count > 8) sb.AppendLine($"  • ... y {peligrosas.Count - 8} más");
                sb.AppendLine();
            }

            if (modificaciones.Count > 0)
            {
                sb.AppendLine(op.ContarFilas ? "Filas que se van a modificar:" : "Sentencias que modifican datos:");
                foreach (var m in modificaciones)
                    sb.AppendLine("  • " + (op.ContarFilas ? ConteoFilas.Describir(m, lineaBase) : $"Línea {m.Linea + lineaBase}: {m.Tipo} {m.Tabla}"));
                var contadas = modificaciones.Where(m => m.Filas.HasValue).ToList();
                if (op.ContarFilas && contadas.Count > 1)
                    sb.AppendLine($"  Total: {contadas.Sum(m => m.Filas.Value):N0} filas");
                sb.AppendLine();
            }

            if (conexion != null)
                sb.AppendLine($"Servidor: {conexion.Servidor}    Base de datos: {conexion.BaseDatos}");

            if (transaccionPropia)
                sb.AppendLine().AppendLine("La consulta ya tiene su propio BEGIN TRANSACTION.");
            else if (modificaciones.Count > 0 && op.Transaccion != ModoTransaccion.Nunca)
                sb.AppendLine().AppendLine("Con transacción: después de ver el resultado decides si guardar (COMMIT) o deshacer (ROLLBACK).");

            return sb.ToString().TrimEnd();
        }
    }
}
