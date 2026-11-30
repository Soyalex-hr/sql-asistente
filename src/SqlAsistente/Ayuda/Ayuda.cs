using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;

namespace SqlAsistente
{
    /// <summary>Abre el manual de uso (incluido dentro del complemento) en el navegador.</summary>
    internal static class Ayuda
    {
        private const string Recurso = "SqlAsistente.Manual.html";

        public static string Version =>
            Assembly.GetExecutingAssembly().GetName().Version is System.Version v ? $"{v.Major}.{v.Minor}.{v.Build}" : "";

        /// <summary>
        /// La primera vez que abre SSMS después de instalar una versión nueva, muestra el manual en "Novedades".
        /// </summary>
        public static void MostrarNovedadesSiEsNuevaVersion()
        {
            try
            {
                var carpeta = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqlAsistente");
                Directory.CreateDirectory(carpeta);
                var marca = Path.Combine(carpeta, "version-vista.txt");
                var vista = File.Exists(marca) ? File.ReadAllText(marca).Trim() : "";
                if (vista == Version) return;

                File.WriteAllText(marca, Version);
                AbrirManual(string.IsNullOrEmpty(vista) ? "inicio" : "novedades");
            }
            catch (Exception ex)
            {
                Registro.Error("Mostrar novedades", ex);
            }
        }

        public static void AbrirManual(string seccion = null)
        {
            var carpeta = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqlAsistente");
            Directory.CreateDirectory(carpeta);
            var ruta = Path.Combine(carpeta, "Manual de uso.html");

            using (var flujo = Assembly.GetExecutingAssembly().GetManifestResourceStream(Recurso))
            {
                if (flujo == null) throw new InvalidOperationException("No se encontró el manual dentro del complemento.");
                using (var lector = new StreamReader(flujo, Encoding.UTF8))
                    File.WriteAllText(ruta, lector.ReadToEnd().Replace("{{VERSION}}", Version), Encoding.UTF8);
            }

            var destino = new Uri(ruta).AbsoluteUri + (string.IsNullOrEmpty(seccion) ? "" : "#" + seccion);
            try
            {
                Process.Start(new ProcessStartInfo(destino) { UseShellExecute = true });
            }
            catch
            {
                // Algunos navegadores no aceptan el #sección: se abre el archivo solo.
                Process.Start(new ProcessStartInfo(ruta) { UseShellExecute = true });
            }
        }
    }
}
