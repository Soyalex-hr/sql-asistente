using System;
using System.Collections.Specialized;
using System.Data.SqlClient;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text.Editor;

namespace SqlAsistente
{
    /// <summary>
    /// Lee la conexión de la ventana de consulta activa de SSMS.
    /// Se usa reflexión para no depender de las DLL internas de SSMS (cambian entre versiones).
    /// </summary>
    internal static class ConexionSsms
    {
        private static Type tipoServiceCache;
        private static bool intentoCarga;
        public static string UltimoError { get; private set; }

        public static InfoConexion ObtenerActual(ITextView vista)
        {
            var op = Opciones.O;
            InfoConexion info = null;

            try
            {
                info = LeerDeSsms();
            }
            catch (Exception ex)
            {
                UltimoError = ex.Message;
            }

            if (info == null && !string.IsNullOrWhiteSpace(op.CadenaConexionManual))
            {
                try
                {
                    var b = new SqlConnectionStringBuilder(op.CadenaConexionManual);
                    info = new InfoConexion
                    {
                        Servidor = b.DataSource,
                        BaseDatos = b.InitialCatalog,
                        Usuario = b.UserID,
                        SeguridadIntegrada = b.IntegratedSecurity,
                        CadenaManual = op.CadenaConexionManual,
                        Origen = "Manual"
                    };
                }
                catch (Exception ex)
                {
                    UltimoError = "Cadena de conexión manual inválida: " + ex.Message;
                }
            }
            else if (info != null
                     && !string.IsNullOrWhiteSpace(op.CadenaConexionManual)
                     && !info.SeguridadIntegrada
                     && string.IsNullOrEmpty(info.Password))
            {
                // Conexión con Entra/MFA u otra sin contraseña disponible: usar la cadena manual.
                info.CadenaManual = op.CadenaConexionManual;
            }

            if (info == null) return null;

            // Base de datos en uso, en este orden:
            //   1) un USE escrito antes del cursor;
            //   2) la base elegida en el desplegable de la barra de SSMS (cambia sin reconectar);
            //   3) la base elegida al conectarse (AdvancedOptions["DATABASE"]).
            var baseUse = BaseDeDatosPorUse(vista, info.Servidor);
            if (!string.IsNullOrEmpty(baseUse))
                return info.ConBaseDatos(baseUse);

            var baseVentana = BaseDeVentanaActiva();
            if (!string.IsNullOrEmpty(baseVentana))
                return info.ConBaseDatos(baseVentana);

            return info;
        }

        private static InfoConexion LeerDeSsms()
        {
            var tipo = BuscarServiceCache();
            if (tipo == null)
            {
                UltimoError = "No se encontró ServiceCache de SSMS.";
                return null;
            }

            var propFactory = tipo.GetProperty("ScriptFactory", BindingFlags.Public | BindingFlags.Static);
            var factory = propFactory?.GetValue(null);
            if (factory == null) return null;

            var infoVentana = LeerPropiedad(factory, propFactory.PropertyType, "CurrentlyActiveWndConnectionInfo");
            if (infoVentana == null)
            {
                UltimoError = "La ventana activa no tiene conexión.";
                return null;
            }

            var ui = LeerPropiedad(infoVentana, null, "UIConnectionInfo");
            if (ui == null) return null;

            var servidor = LeerPropiedad(ui, null, "ServerName") as string;
            if (string.IsNullOrEmpty(servidor)) return null;

            var usuario = LeerPropiedad(ui, null, "UserName") as string;
            var password = LeerPropiedad(ui, null, "Password") as string;
            int autenticacion = 0;
            try { autenticacion = Convert.ToInt32(LeerPropiedad(ui, null, "AuthenticationType") ?? 0); } catch { }

            string baseDatos = null;
            if (LeerPropiedad(ui, null, "AdvancedOptions") is NameValueCollection avanzadas)
                baseDatos = avanzadas["DATABASE"];

            // 0 = Windows. Si no hay usuario también se asume Windows.
            bool integrada = autenticacion == 0 || string.IsNullOrEmpty(usuario);

            return new InfoConexion
            {
                Servidor = servidor,
                BaseDatos = baseDatos,
                Usuario = usuario,
                Password = password,
                SeguridadIntegrada = integrada,
                Origen = "SSMS"
            };
        }

        private static Type BuscarServiceCache()
        {
            // Si no se encontró, se vuelve a buscar en cada llamada:
            // el ensamblado de SSMS puede cargarse después de abrir la primera consulta.
            if (tipoServiceCache != null) return tipoServiceCache;

            const string nombreTipo = "Microsoft.SqlServer.Management.UI.VSIntegration.ServiceCache";
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    var t = asm.GetType(nombreTipo, false);
                    if (t != null) return tipoServiceCache = t;
                }
                catch
                {
                    // ensamblados dinámicos o con errores de carga
                }
            }

            if (intentoCarga) return null;
            intentoCarga = true;
            try
            {
                var asm = Assembly.Load("SqlPackageBase");
                tipoServiceCache = asm?.GetType(nombreTipo, false);
            }
            catch
            {
                // no disponible
            }
            return tipoServiceCache;
        }

        /// <summary>Lee una propiedad buscando también en las interfaces (implementaciones explícitas).</summary>
        private static object LeerPropiedad(object objeto, Type tipoDeclarado, string nombre)
        {
            if (objeto == null) return null;

            PropertyInfo prop = null;
            if (tipoDeclarado != null)
            {
                prop = tipoDeclarado.GetProperty(nombre)
                       ?? tipoDeclarado.GetInterfaces().Select(i => i.GetProperty(nombre)).FirstOrDefault(p => p != null);
            }

            var tipo = objeto.GetType();
            if (prop == null)
                prop = tipo.GetProperty(nombre, BindingFlags.Public | BindingFlags.Instance);
            if (prop == null)
                prop = tipo.GetInterfaces().Select(i => i.GetProperty(nombre)).FirstOrDefault(p => p != null);

            try
            {
                return prop?.GetValue(objeto);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Base de datos actual de la ventana de consulta activa (la del desplegable de SSMS).
        /// SSMS la guarda en la propiedad CurrentDB del editor de consultas (SqlScriptEditorControl).
        /// </summary>
        private static string BaseDeVentanaActiva()
        {
            if (!ThreadHelper.CheckAccess()) return null; // solo desde el hilo de la interfaz
            try
            {
                var monitor = ServiceProvider.GlobalProvider.GetService(typeof(SVsShellMonitorSelection)) as IVsMonitorSelection;
                if (monitor == null) return null;

                var elemento = (uint)VSConstants.VSSELELEMID.SEID_DocumentFrame;
                if (monitor.GetCurrentElementValue(elemento, out object valor) != VSConstants.S_OK) return null;
                if (!(valor is IVsWindowFrame marco)) return null;

                if (marco.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out object vistaDocumento) != VSConstants.S_OK)
                    return null;

                return LeerCurrentDb(vistaDocumento);
            }
            catch
            {
                return null;
            }
        }

        private static string LeerCurrentDb(object objeto)
        {
            const BindingFlags banderas = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (var tipo = objeto?.GetType(); tipo != null; tipo = tipo.BaseType)
            {
                var propiedad = tipo.GetProperty("CurrentDB", banderas);
                if (propiedad == null) continue;
                try
                {
                    return propiedad.GetValue(objeto) as string;
                }
                catch
                {
                    return null;
                }
            }
            return null;
        }

        private static readonly Regex RegexUse = new Regex(@"^\s*USE\s+(\[(?<n>[^\]]+)\]|(?<n>[A-Za-z_][\w@$#]*))\s*;?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

        /// <summary>
        /// Último USE que aparece antes del cursor, solo si ya está terminado:
        /// tiene que estar en una línea anterior a la del cursor (no a medio escribir, como "use da")
        /// y, si ya se conocen las bases del servidor, tiene que ser una de ellas.
        /// </summary>
        private static string BaseDeDatosPorUse(ITextView vista, string servidor)
        {
            if (vista == null) return null;
            try
            {
                var snapshot = vista.TextBuffer.CurrentSnapshot;
                var lineaCursor = vista.Caret.Position.BufferPosition.GetContainingLine();
                int hasta = lineaCursor.Start.Position;
                int desde = Math.Max(0, hasta - 50000);
                if (hasta <= desde) return null;

                var coincidencias = RegexUse.Matches(snapshot.GetText(desde, hasta - desde));
                for (int i = coincidencias.Count - 1; i >= 0; i--)
                {
                    var nombre = coincidencias[i].Groups["n"].Value;
                    var conocidas = CacheEsquema.BasesConocidas(servidor);
                    if (conocidas == null || conocidas.Contains(nombre, StringComparer.OrdinalIgnoreCase))
                        return nombre;
                }
                return null;
            }
            catch
            {
                return null;
            }
        }
    }
}
