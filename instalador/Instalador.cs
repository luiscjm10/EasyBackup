using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Instalador de EasyBackup")]
[assembly: AssemblyProduct("EasyBackup")]
[assembly: AssemblyCompany("luiscjm10")]
[assembly: AssemblyCopyright("Desarrollado por luiscjm10 - github.com/luiscjm10")]
[assembly: AssemblyVersion("1.1.0.0")]

namespace RespaldoContable.Instalador
{
    // El mismo ejecutable instala y desinstala (se copia como Desinstalar.exe).
    static class Program
    {
        const string Title = "EasyBackup";
        const string AppExe = "EasyBackup.exe";
        const string UninstallExe = "Desinstalar.exe";
        const string Readme = "LEEME.md";
        const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\EasyBackup";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        [STAThread]
        static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            try
            {
                // --prueba <carpeta>: instala solo ahi, sin permisos, registro ni accesos reales.
                if (args.Length == 2 && args[0] == "--prueba")
                {
                    string root = Path.GetFullPath(args[1]);
                    CopyFiles(root);
                    CreateShortcuts(Path.Combine(root, "accesos"), Path.Combine(root, "accesos"), root);
                    return 0;
                }

                bool uninstall = args.Contains("/desinstalar")
                    || Path.GetFileName(Application.ExecutablePath).Equals(UninstallExe, StringComparison.OrdinalIgnoreCase);

                if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(Application.ExecutablePath, uninstall ? "/desinstalar" : "")
                        {
                            Verb = "runas",
                            UseShellExecute = true
                        });
                    }
                    catch (System.ComponentModel.Win32Exception) { return 1; }  // el usuario cancelo
                    return 0;
                }

                if (uninstall) Uninstall();
                else Install();
                return 0;
            }
            catch (Exception ex)
            {
                if (args.Length > 0 && args[0] == "--prueba") Console.Error.WriteLine(ex);
                else MessageBox.Show("No se pudo completar:\n" + ex.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        static string InstallDir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EasyBackup"); }
        }

        static string Desktop { get { return Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory); } }

        static string StartMenu { get { return Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms); } }

        static bool Ask(string text)
        {
            return MessageBox.Show(text, Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        }

        static bool CloseApp()
        {
            Process[] running = new[] { "EasyBackup", "RespaldoFacil", "RespaldoContable" }
                .SelectMany(n => Process.GetProcessesByName(n)).ToArray();
            if (running.Length == 0) return true;
            if (!Ask("EasyBackup está abierto. Para continuar hay que cerrarlo; si hay una copia en curso se terminará después.\n\n¿Cerrarlo?"))
                return false;
            foreach (Process p in running)
            {
                p.Kill();
                p.WaitForExit(10000);
            }
            return true;
        }

        static void Install()
        {
            if (!Ask("Se instalará EasyBackup en:\n" + InstallDir + "\n\n¿Continuar?")) return;
            if (!CloseApp()) return;

            CopyFiles(InstallDir);
            CreateShortcuts(Desktop, StartMenu, InstallDir);
            RemoveOldName();
            using (RegistryKey key = Registry.LocalMachine.CreateSubKey(UninstallKey))
            {
                key.SetValue("DisplayName", Title);
                key.SetValue("DisplayVersion", "1.1");
                key.SetValue("Publisher", "luiscjm10");
                key.SetValue("URLInfoAbout", "https://github.com/luiscjm10");
                key.SetValue("InstallLocation", InstallDir);
                key.SetValue("DisplayIcon", Path.Combine(InstallDir, AppExe));
                key.SetValue("UninstallString", "\"" + Path.Combine(InstallDir, UninstallExe) + "\"");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }

            // explorer.exe abre la app sin permisos de administrador, con el usuario que inicio sesion.
            // La propia app se registra para arrancar con Windows.
            Process.Start("explorer.exe", "\"" + Path.Combine(InstallDir, AppExe) + "\"");
            MessageBox.Show("Instalación terminada. La aplicación se está abriendo.", Title);
        }

        // Quita las instalaciones con nombres anteriores. La configuracion la conserva la app.
        static void RemoveOldName()
        {
            RemoveOld("Respaldo Contable", "RespaldoContable");
            RemoveOld("Respaldo Fácil", "RespaldoFacil");
        }

        static void RemoveOld(string title, string id)
        {
            File.Delete(Path.Combine(Desktop, title + ".lnk"));
            File.Delete(Path.Combine(StartMenu, title + ".lnk"));
            using (RegistryKey run = Registry.CurrentUser.OpenSubKey(RunKey, true))
                if (run != null) run.DeleteValue(id, false);
            Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + id, false);

            string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), id);
            if (!Directory.Exists(old)) return;
            foreach (string name in new[] { id + ".exe", Readme, UninstallExe })
                File.Delete(Path.Combine(old, name));
            if (!Directory.EnumerateFileSystemEntries(old).Any()) Directory.Delete(old);
        }

        static void CopyFiles(string dir)
        {
            Directory.CreateDirectory(dir);
            Extract(AppExe, Path.Combine(dir, AppExe));
            Extract(Readme, Path.Combine(dir, Readme));
            File.Copy(Application.ExecutablePath, Path.Combine(dir, UninstallExe), true);
        }

        static void Extract(string resource, string target)
        {
            using (Stream input = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
            using (var output = new FileStream(target, FileMode.Create, FileAccess.Write))
                input.CopyTo(output);
        }

        static void CreateShortcuts(string desktop, string startMenu, string dir)
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            foreach (string folder in new[] { desktop, startMenu })
            {
                Directory.CreateDirectory(folder);
                dynamic link = shell.CreateShortcut(Path.Combine(folder, Title + ".lnk"));
                link.TargetPath = Path.Combine(dir, AppExe);
                link.WorkingDirectory = dir;
                link.Description = "Copias de seguridad al disco externo";
                link.Save();
            }
        }

        static void Uninstall()
        {
            if (!Ask("¿Desinstalar EasyBackup?\n\nLas copias del disco externo y la configuración no se borran.")) return;
            if (!CloseApp()) return;

            File.Delete(Path.Combine(Desktop, Title + ".lnk"));
            File.Delete(Path.Combine(StartMenu, Title + ".lnk"));
            using (RegistryKey run = Registry.CurrentUser.OpenSubKey(RunKey, true))
                if (run != null) run.DeleteValue("EasyBackup", false);
            Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
            File.Delete(Path.Combine(InstallDir, AppExe));
            File.Delete(Path.Combine(InstallDir, Readme));
            MessageBox.Show("EasyBackup se desinstaló.", Title);

            // Este ejecutable no puede borrarse mientras corre: lo hace cmd unos segundos despues.
            // Sin /s: la carpeta solo se elimina si quedo vacia.
            Process.Start(new ProcessStartInfo("cmd.exe",
                "/c ping 127.0.0.1 -n 4 >nul & del \"" + Path.Combine(InstallDir, UninstallExe) + "\" & rmdir \"" + InstallDir + "\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WorkingDirectory = Path.GetTempPath()
            });
        }
    }
}
