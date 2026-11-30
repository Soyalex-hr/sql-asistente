using System;
using System.Collections.Concurrent;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Utilities;

namespace SqlAsistente
{
    /// <summary>
    /// Empieza a leer las tablas de la base de datos apenas se abre o se activa una ventana de consulta,
    /// para que estén listas antes de escribir el primer FROM.
    /// También avisa en la barra de estado mientras se cargan y cuando terminan (o fallan).
    /// </summary>
    [Export(typeof(IWpfTextViewCreationListener))]
    [ContentType("text")]
    [TextViewRole(PredefinedTextViewRoles.Editable)]
    internal sealed class Precarga : IWpfTextViewCreationListener
    {
        /// <summary>Claves de conexión que ya tienen un aviso pendiente (para no repetirlo).</summary>
        private static readonly ConcurrentDictionary<string, bool> avisando = new ConcurrentDictionary<string, bool>();

        public void TextViewCreated(IWpfTextView vista)
        {
            try
            {
                if (!EditorSql.EsSql(vista.TextBuffer)) return;

                ResolverEnsamblados.Registrar();
                vista.GotAggregateFocus += (s, e) => Precargar(vista);

                // La conexión de una ventana nueva se asigna un instante después de crearla.
                _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                {
                    await Task.Delay(1500);
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    Precargar(vista);
                });
            }
            catch (Exception ex)
            {
                Registro.Error("Precarga (ventana nueva)", ex);
            }
        }

        private static void Precargar(IWpfTextView vista)
        {
            try
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (vista.IsClosed || !Opciones.O.AutocompletadoActivo) return;

                var conexion = ConexionSsms.ObtenerActual(vista);
                if (conexion != null) AvisarSiNoEstaLista(conexion);
            }
            catch (Exception ex)
            {
                Registro.Error("Precarga de tablas", ex);
            }
        }

        /// <summary>
        /// Si las tablas de esa base todavía no están en memoria, inicia la lectura y muestra
        /// "cargando..." en la barra de estado; al terminar muestra cuántas tablas se leyeron o el error.
        /// </summary>
        public static void AvisarSiNoEstaLista(InfoConexion conexion)
        {
            var tarea = CacheEsquema.ObtenerAsync(conexion);
            if (tarea.Status == TaskStatus.RanToCompletion && tarea.Result != null) return;
            if (!avisando.TryAdd(conexion.Clave, true)) return;

            var nombreBase = string.IsNullOrEmpty(conexion.BaseDatos) ? conexion.Servidor : conexion.BaseDatos;
            EstadoSeguro($"SQL Asistente: leyendo tablas y columnas de {nombreBase}...");

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                string mensaje;
                try
                {
                    var esquema = await tarea;
                    if (esquema == null)
                    {
                        // Falló hace poco y está en espera de reintento.
                        var error = CacheEsquema.UltimoError(conexion);
                        mensaje = error == null ? null : $"SQL Asistente: no se pudieron leer las tablas de {nombreBase}: {error}";
                    }
                    else
                    {
                        int tablas = esquema.TablasYVistas.Count();
                        mensaje = $"SQL Asistente: {tablas} tablas y vistas de {esquema.BaseDatos} listas " +
                                  $"({esquema.Duracion.TotalSeconds:0.0} s).";
                    }
                }
                catch (Exception ex)
                {
                    mensaje = $"SQL Asistente: no se pudieron leer las tablas de {nombreBase}: {ex.Message}";
                }
                finally
                {
                    avisando.TryRemove(conexion.Clave, out _);
                }

                if (mensaje == null) return;
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                EditorHelper.Estado(mensaje);
            });
        }

        private static void EstadoSeguro(string texto)
        {
            if (ThreadHelper.CheckAccess())
            {
                EditorHelper.Estado(texto);
                return;
            }
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                EditorHelper.Estado(texto);
            });
        }
    }
}
