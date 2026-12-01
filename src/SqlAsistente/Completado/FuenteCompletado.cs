using System;
using System.Collections.Immutable;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Core.Imaging;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion.Data;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Adornments;
using Microsoft.VisualStudio.Text.Editor;

namespace SqlAsistente
{
    /// <summary>Fuente de sugerencias para el editor de consultas de SSMS.</summary>
    internal sealed class FuenteCompletado : IAsyncCompletionSource
    {
        private const string ClaveConexion = "SqlAsistente.Conexion";
        private const string ClaveValor = "SqlAsistente.Valor";
        private static readonly Regex RegexUltimaPalabra = new Regex(@"([A-Za-z_]+)\s*$", RegexOptions.Compiled);

        private static readonly string[] PalabrasQueDisparanConEspacio =
            { "FROM", "JOIN", "ON", "EXEC", "EXECUTE", "USE", "UPDATE", "INTO", "APPLY", "BY" };

        /// <summary>No participar, pero con un rango válido (un rango vacío sin texto da errores en el editor).</summary>
        private static CompletionStartData NoParticipaEn(SnapshotPoint punto) =>
            new CompletionStartData(CompletionParticipation.DoesNotProvideItems, new SnapshotSpan(punto, 0));

        private readonly ITextView vista;

        public FuenteCompletado(ITextView vista)
        {
            this.vista = vista;
        }

        public CompletionStartData InitializeCompletion(CompletionTrigger trigger, SnapshotPoint punto, CancellationToken token)
        {
            try
            {
                var op = Opciones.O;
                if (!op.AutocompletadoActivo || !EsEditorSql(op))
                    return NoParticipaEn(punto);

                bool invocado = trigger.Reason == CompletionTriggerReason.Invoke
                                || trigger.Reason == CompletionTriggerReason.InvokeAndCommitIfUnique;

                if (!invocado && (trigger.Reason != CompletionTriggerReason.Insertion || !op.MostrarAutomaticamente))
                    return NoParticipaEn(punto);

                var snapshot = punto.Snapshot;
                int pos = punto.Position;

                int inicio = pos;
                while (inicio > 0 && EsCaracterPalabra(snapshot[inicio - 1])) inicio--;
                int fin = pos;
                while (fin < snapshot.Length && EsCaracterPalabra(snapshot[fin])) fin++;

                int desde = Math.Max(0, inicio - 100000);
                var previo = snapshot.GetText(desde, inicio - desde);

                // Valores reales de la columna: WHERE Estado = '|
                vista.Properties.RemoveProperty(ClaveValor);
                if (op.SugerirValores && (invocado || trigger.Character == '\''))
                {
                    var cv = ContextoValor.Detectar(previo, invocado);
                    if (cv != null && !ContextoSql.EnComentarioOCadena(previo.Substring(0, cv.InicioExpresion)))
                    {
                        cv.HayCierre = fin < snapshot.Length && snapshot[fin] == '\'';
                        vista.Properties.AddProperty(ClaveValor, cv);
                        GuardarConexion();
                        return new CompletionStartData(CompletionParticipation.ProvidesItems,
                            new SnapshotSpan(snapshot, inicio, fin - inicio));
                    }
                }

                if (ContextoSql.EnComentarioOCadena(previo))
                    return NoParticipaEn(punto);

                if (!invocado)
                {
                    char c = trigger.Character;
                    if (c == '.')
                    {
                        // alias.columna
                    }
                    else if (c == ' ')
                    {
                        var m = RegexUltimaPalabra.Match(previo);
                        if (!m.Success || !PalabrasQueDisparanConEspacio.Contains(m.Groups[1].Value.ToUpperInvariant()))
                            return NoParticipaEn(punto);
                    }
                    else if (EsCaracterPalabra(c))
                    {
                        // No sugerir al escribir números ni variables (@x).
                        if (inicio < snapshot.Length && (char.IsDigit(snapshot[inicio]) || snapshot[inicio] == '@'))
                            return NoParticipaEn(punto);
                    }
                    else
                    {
                        return NoParticipaEn(punto);
                    }
                }

                GuardarConexion();
                return new CompletionStartData(CompletionParticipation.ProvidesItems, new SnapshotSpan(snapshot, inicio, fin - inicio));
            }
            catch (Exception ex)
            {
                Registro.Error("InitializeCompletion", ex);
                return NoParticipaEn(punto);
            }
        }

        /// <summary>La conexión se lee aquí porque InitializeCompletion corre en el hilo de la interfaz.</summary>
        private void GuardarConexion()
        {
            var conexion = ConexionSsms.ObtenerActual(vista);
            vista.Properties.RemoveProperty(ClaveConexion);
            if (conexion != null)
            {
                vista.Properties.AddProperty(ClaveConexion, conexion);
                Precarga.AvisarSiNoEstaLista(conexion);
            }
        }

        public async Task<CompletionContext> GetCompletionContextAsync(IAsyncCompletionSession session, CompletionTrigger trigger,
            SnapshotPoint triggerLocation, SnapshotSpan applicableToSpan, CancellationToken token)
        {
            try
            {
                vista.Properties.TryGetProperty(ClaveConexion, out InfoConexion conexion);

                EsquemaBd esquema = null;
                if (conexion != null)
                {
                    var tarea = CacheEsquema.ObtenerAsync(conexion);
                    // La primera lectura de una base grande puede tardar: se espera hasta 8 segundos.
                    if (tarea.Status != TaskStatus.RanToCompletion)
                        await Task.WhenAny(tarea, Task.Delay(8000, token)).ConfigureAwait(false);
                    if (tarea.Status == TaskStatus.RanToCompletion)
                        esquema = tarea.Result;
                }

                token.ThrowIfCancellationRequested();

                var snapshot = applicableToSpan.Snapshot;
                var ctx = ContextoSql.Analizar(snapshot.GetText(), applicableToSpan.Start.Position);

                var deValores = new System.Collections.Generic.List<Sugerencia>();
                if (vista.Properties.TryGetProperty(ClaveValor, out ContextoValor valor))
                {
                    deValores = await ValoresAsync(valor, ctx, esquema, conexion, token).ConfigureAwait(false);
                    // Dentro de comillas solo tienen sentido los valores.
                    if (valor.DentroDeComillas)
                        return new CompletionContext(deValores.Select(Convertir).ToImmutableArray());
                }

                // Con Ctrl+Espacio después de "=": valores primero y luego lo de siempre (columnas, funciones...).
                var sugerencias = GeneradorSugerencias.Generar(ctx, esquema, Opciones.O);
                sugerencias.InsertRange(0, deValores);

                CerrarAlCompletarPalabra(session);

                var items = sugerencias.Select(Convertir).ToImmutableArray();
                return new CompletionContext(items);
            }
            catch (OperationCanceledException)
            {
                return CompletionContext.Empty;
            }
            catch (Exception ex)
            {
                Registro.Error("GetCompletionContextAsync", ex);
                return CompletionContext.Empty;
            }
        }

        private static async Task<System.Collections.Generic.List<Sugerencia>> ValoresAsync(ContextoValor cv, ContextoSql ctx,
            EsquemaBd esquema, InfoConexion conexion, CancellationToken token)
        {
            var vacia = new System.Collections.Generic.List<Sugerencia>();
            if (conexion == null || !ValoresColumna.Resolver(cv, ctx, esquema, out var tabla, out var columna))
                return vacia;

            var valores = await ValoresColumna.ObtenerAsync(conexion, tabla, columna, token).ConfigureAwait(false);
            return valores == null || valores.Count == 0 ? vacia : ValoresColumna.Sugerencias(cv, columna, valores);
        }

        public Task<object> GetDescriptionAsync(IAsyncCompletionSession session, CompletionItem item, CancellationToken token)
        {
            try
            {
                if (item.Properties.TryGetProperty(typeof(Sugerencia), out Sugerencia s))
                    return Task.FromResult<object>(s.ObtenerDescripcion() ?? s.Insertar);
            }
            catch (Exception ex)
            {
                Registro.Error("Descripción de sugerencia", ex);
            }
            return Task.FromResult<object>(null);
        }

        /// <summary>
        /// Cierra la lista cuando lo escrito ya es una palabra clave completa ("where", "from"...)
        /// y ninguna otra sugerencia empieza por ese texto.
        /// </summary>
        private static void CerrarAlCompletarPalabra(IAsyncCompletionSession session)
        {
            if (session.Properties.ContainsProperty(typeof(FuenteCompletado)))
                return;
            session.Properties.AddProperty(typeof(FuenteCompletado), true);

            session.ItemsUpdated += (s, e) =>
            {
                try
                {
                    var visibles = e.Items?.Items;
                    if (session.IsDismissed || visibles == null)
                        return;

                    var escrito = session.ApplicableToSpan.GetText(session.TextView.TextSnapshot).Trim();
                    if (PalabraYaCompleta(escrito, visibles))
                        CerrarSesion(session);
                }
                catch (Exception ex)
                {
                    Registro.Error("Cerrar sugerencias", ex);
                }
            };
        }

        internal static bool PalabraYaCompleta(string escrito, System.Collections.Generic.IEnumerable<CompletionItem> visibles)
        {
            if (string.IsNullOrEmpty(escrito))
                return false;

            bool esPalabraClave = false;
            foreach (var item in visibles)
            {
                if (!item.Properties.TryGetProperty(typeof(Sugerencia), out Sugerencia sug))
                    continue;

                var filtro = sug.Filtro ?? sug.Texto ?? "";
                if (string.Equals(filtro, escrito, StringComparison.OrdinalIgnoreCase))
                {
                    if (sug.Tipo == TipoSugerencia.PalabraClave)
                        esPalabraClave = true;
                }
                else if (filtro.StartsWith(escrito, StringComparison.OrdinalIgnoreCase))
                {
                    // Hay otra opción más larga (ej. "in" → "INNER JOIN"): la lista sigue abierta.
                    return false;
                }
            }
            return esPalabraClave;
        }

        private static void CerrarSesion(IAsyncCompletionSession session)
        {
            _ = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                try
                {
                    if (!session.IsDismissed)
                        session.Dismiss();
                }
                catch (Exception ex)
                {
                    Registro.Error("Cerrar sugerencias", ex);
                }
            });
        }

        private CompletionItem Convertir(Sugerencia s)
        {
            var item = new CompletionItem(
                s.Texto,
                this,
                Icono(s.Tipo),
                ImmutableArray<CompletionFilter>.Empty,
                s.Sufijo ?? "",
                s.InsertarPerezoso != null ? s.Texto : (s.Insertar ?? s.Texto),
                s.Orden + "_" + s.Texto,
                s.Filtro ?? s.Texto,
                ImmutableArray<ImageElement>.Empty);
            item.Properties.AddProperty(typeof(Sugerencia), s);
            return item;
        }

        private static ImageElement Icono(TipoSugerencia tipo)
        {
            ImageMoniker m;
            switch (tipo)
            {
                case TipoSugerencia.Columna:
                case TipoSugerencia.Condicion:
                    m = KnownMonikers.Field; break;
                case TipoSugerencia.Procedimiento:
                case TipoSugerencia.Funcion:
                case TipoSugerencia.FuncionTabla:
                    m = KnownMonikers.Method; break;
                case TipoSugerencia.Snippet:
                    m = KnownMonikers.Snippet; break;
                case TipoSugerencia.BaseDatos:
                    m = KnownMonikers.Database; break;
                case TipoSugerencia.Esquema:
                    m = KnownMonikers.Namespace; break;
                case TipoSugerencia.PalabraClave:
                    m = KnownMonikers.IntellisenseKeyword; break;
                case TipoSugerencia.Alias:
                    m = KnownMonikers.LocalVariable; break;
                case TipoSugerencia.Valor:
                    m = KnownMonikers.EnumerationItemPublic; break;
                default:
                    m = KnownMonikers.Table; break;
            }
            return new ImageElement(new ImageId(m.Guid, m.Id));
        }

        private bool EsEditorSql(PaginaOpciones op)
        {
            if (!op.SoloEditorSql) return true;

            var tipo = vista.TextBuffer.ContentType;
            if (tipo != null && (tipo.TypeName.IndexOf("sql", StringComparison.OrdinalIgnoreCase) >= 0
                                 || tipo.BaseTypes.Any(b => b.TypeName.IndexOf("sql", StringComparison.OrdinalIgnoreCase) >= 0)))
                return true;

            var ruta = EditorHelper.RutaDocumento(vista.TextBuffer);
            return ruta != null && ruta.EndsWith(".sql", StringComparison.OrdinalIgnoreCase);
        }

        private static bool EsCaracterPalabra(char c) =>
            char.IsLetterOrDigit(c) || c == '_' || c == '#' || c == '$' || c == '@';
    }
}
