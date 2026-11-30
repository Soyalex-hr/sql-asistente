using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

namespace SqlAsistente
{
    /// <summary>
    /// SSMS trae su propia copia de ScriptDom. Si la versión no coincide con la nuestra,
    /// este manejador carga la DLL que viene dentro de la carpeta del complemento.
    /// </summary>
    internal static class ResolverEnsamblados
    {
        private static int registrado;

        public static void Registrar()
        {
            if (Interlocked.Exchange(ref registrado, 1) == 1) return;
            AppDomain.CurrentDomain.AssemblyResolve += AlResolver;
        }

        private static Assembly AlResolver(object sender, ResolveEventArgs e)
        {
            try
            {
                var nombre = new AssemblyName(e.Name).Name;
                if (!nombre.StartsWith("Microsoft.SqlServer.TransactSql.ScriptDom", StringComparison.OrdinalIgnoreCase))
                    return null;

                var carpeta = Path.GetDirectoryName(typeof(ResolverEnsamblados).Assembly.Location);
                var ruta = Path.Combine(carpeta ?? "", nombre + ".dll");
                return File.Exists(ruta) ? Assembly.LoadFrom(ruta) : null;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Registro de errores en %LOCALAPPDATA%\SqlAsistente\errores.log (con el detalle técnico),
    /// para poder diagnosticar problemas que solo pasan en el equipo del usuario.
    /// </summary>
    internal static class Registro
    {
        private const long TamanoMaximo = 1024 * 1024; // 1 MB
        private static readonly object candado = new object();

        public static string RutaArchivo => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SqlAsistente",
            "errores.log");

        public static void Error(string mensaje, Exception ex)
        {
            Debug.WriteLine($"[SQL Asistente] {mensaje}: {ex}");
            Escribir($"ERROR {mensaje}: {ex}");
        }

        public static void Info(string mensaje)
        {
            Debug.WriteLine($"[SQL Asistente] {mensaje}");
        }

        private static void Escribir(string texto)
        {
            try
            {
                lock (candado)
                {
                    var ruta = RutaArchivo;
                    Directory.CreateDirectory(Path.GetDirectoryName(ruta));

                    // Si crece demasiado se guarda como .old y se empieza de nuevo.
                    var info = new FileInfo(ruta);
                    if (info.Exists && info.Length > TamanoMaximo)
                    {
                        var viejo = ruta + ".old";
                        if (File.Exists(viejo)) File.Delete(viejo);
                        File.Move(ruta, viejo);
                    }

                    File.AppendAllText(ruta, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {texto}{Environment.NewLine}");
                }
            }
            catch
            {
                // El registro nunca debe causar otro error.
            }
        }
    }
}
