using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace RespaldoContable
{
    public class SourceFolder
    {
        public string Path { get; set; }
        // Nombre de la subcarpeta en el destino. Se fija al crear la tarea para que no cambie.
        public string Folder { get; set; }
        // Subcarpetas que no se copian, como rutas relativas a Path. Lo nuevo se copia.
        public List<string> Excluded { get; set; }

        public SourceFolder() { Excluded = new List<string>(); }
    }

    public class Destination
    {
        public string VolumeId { get; set; }      // numero de serie del volumen; vacio en rutas de red
        public string VolumeLabel { get; set; }
        public string RelativePath { get; set; }  // carpeta dentro del volumen
        public string LastPath { get; set; }      // ruta completa la ultima vez que se vio

        public string Describe()
        {
            if (string.IsNullOrEmpty(VolumeId)) return LastPath;
            string name = string.IsNullOrEmpty(VolumeLabel) ? "Disco sin nombre" : VolumeLabel;
            return name + " (" + VolumeId + ") \\ " + RelativePath;
        }
    }

    public class BackupTask
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Folder { get; set; }
        public bool Paused { get; set; }
        public List<SourceFolder> Sources { get; set; }
        public Destination Dest { get; set; }

        public bool Auto { get; set; }
        public bool Scheduled { get; set; }
        public bool Daily { get; set; }           // false: cada X horas
        public int IntervalHours { get; set; }
        public int Hour { get; set; }
        public int Minute { get; set; }
        public List<int> Days { get; set; }       // DayOfWeek: 0 = domingo

        // Estado (ticks UTC, 0 = nunca)
        public long ScheduleMark { get; set; }
        public long LastSuccess { get; set; }
        public long Since { get; set; }           // referencia para avisar si nunca hubo copia
        public bool Pending { get; set; }
        public string LastMessage { get; set; }

        public BackupTask()
        {
            Id = Guid.NewGuid().ToString("N");
            Sources = new List<SourceFolder>();
            Dest = new Destination();
            Days = new List<int> { 1, 2, 3, 4, 5 };
            IntervalHours = 4;
            Hour = 17;
            Since = DateTime.UtcNow.Ticks;
            ScheduleMark = DateTime.UtcNow.Ticks;
        }
    }

    public class Settings
    {
        public bool StartWithWindows { get; set; }
        public bool Notifications { get; set; }
        public int KeepVersions { get; set; }
        public int KeepDailyDays { get; set; }
        public int KeepDeletedDays { get; set; }
        public int WarnDays { get; set; }
        public int ReviewMinutes { get; set; }
        public int QuietSeconds { get; set; }
        public bool WelcomeShown { get; set; }

        public Settings()
        {
            StartWithWindows = true;
            Notifications = true;
            KeepVersions = 3;
            KeepDailyDays = 7;
            WarnDays = 3;
            ReviewMinutes = 30;
            QuietSeconds = 10;
        }
    }

    public class AppConfig
    {
        public Settings Settings { get; set; }
        public List<BackupTask> Tasks { get; set; }

        public AppConfig()
        {
            Settings = new Settings();
            Tasks = new List<BackupTask>();
        }
    }

    public class HistoryEntry
    {
        public long Time { get; set; }
        public string Task { get; set; }
        public string Reason { get; set; }
        public string Summary { get; set; }
        public List<string> Details { get; set; }
    }

    public class Store
    {
        public readonly string Dir;
        public readonly object Sync = new object();
        public AppConfig Config;
        public string LoadWarning;

        string ConfigFile { get { return Path.Combine(Dir, "config.json"); } }
        string HistoryFile { get { return Path.Combine(Dir, "historial.jsonl"); } }

        public Store(string dir)
        {
            Dir = dir;
            Directory.CreateDirectory(dir);
            Load();
        }

        static JavaScriptSerializer Json()
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        }

        // Copia la configuracion y el historial de otra carpeta si aqui aun no hay nada.
        public static void Migrate(string oldDir, string newDir)
        {
            if (File.Exists(Path.Combine(newDir, "config.json")) || !File.Exists(Path.Combine(oldDir, "config.json"))) return;
            Directory.CreateDirectory(newDir);
            foreach (string name in new[] { "historial.jsonl", "config.json.bak", "config.json" })
            {
                string from = Path.Combine(oldDir, name);
                if (File.Exists(from)) File.Copy(from, Path.Combine(newDir, name), true);
            }
        }

        public static T Clone<T>(T value)
        {
            return Json().Deserialize<T>(Json().Serialize(value));
        }

        void Load()
        {
            bool existed = false;
            foreach (string file in new[] { ConfigFile, ConfigFile + ".bak" })
            {
                if (!File.Exists(file)) continue;
                existed = true;
                try
                {
                    Config = Json().Deserialize<AppConfig>(File.ReadAllText(file, Encoding.UTF8));
                    if (Config != null && Config.Tasks != null && Config.Settings != null)
                    {
                        if (file != ConfigFile) LoadWarning = "La configuración estaba dañada. Se recuperó la copia anterior: revise las tareas.";
                        return;
                    }
                }
                catch (Exception) { }
            }
            Config = new AppConfig();
            if (existed)
            {
                if (File.Exists(ConfigFile)) File.Copy(ConfigFile, ConfigFile + ".danado", true);
                LoadWarning = "No se pudo leer la configuración. Hay que crear las tareas de nuevo.";
            }
        }

        public void Save()
        {
            lock (Sync)
            {
                string tmp = ConfigFile + ".tmp";
                byte[] data = Encoding.UTF8.GetBytes(Json().Serialize(Config));
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                {
                    fs.Write(data, 0, data.Length);
                    fs.Flush(true);
                }
                if (File.Exists(ConfigFile)) File.Replace(tmp, ConfigFile, ConfigFile + ".bak");
                else File.Move(tmp, ConfigFile);
            }
        }

        public BackupTask Find(string id)
        {
            lock (Sync) return Config.Tasks.FirstOrDefault(t => t.Id == id);
        }

        public void AddHistory(HistoryEntry entry)
        {
            lock (Sync)
            {
                try
                {
                    var info = new FileInfo(HistoryFile);
                    if (info.Exists && info.Length > 2 * 1024 * 1024)
                    {
                        string[] lines = File.ReadAllLines(HistoryFile, Encoding.UTF8);
                        File.WriteAllLines(HistoryFile, lines.Skip(Math.Max(0, lines.Length - 500)), Encoding.UTF8);
                    }
                    File.AppendAllText(HistoryFile, Json().Serialize(entry) + Environment.NewLine, Encoding.UTF8);
                }
                catch (IOException) { }
            }
        }

        // Las mas recientes primero.
        public List<HistoryEntry> ReadHistory(int max)
        {
            var result = new List<HistoryEntry>();
            lock (Sync)
            {
                if (!File.Exists(HistoryFile)) return result;
                foreach (string line in File.ReadAllLines(HistoryFile, Encoding.UTF8).Reverse())
                {
                    if (result.Count >= max) break;
                    try { result.Add(Json().Deserialize<HistoryEntry>(line)); }
                    catch (Exception) { }
                }
            }
            return result;
        }

        public static string SafeName(string name, IEnumerable<string> taken)
        {
            var sb = new StringBuilder();
            foreach (char c in name ?? "")
                sb.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
            string clean = sb.ToString().Trim().TrimEnd('.');
            if (clean.Length == 0 || clean.Equals("_Versiones", StringComparison.OrdinalIgnoreCase)
                || clean.Equals("_Borrados", StringComparison.OrdinalIgnoreCase)) clean = "Carpeta";
            var used = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
            string result = clean;
            for (int i = 2; used.Contains(result); i++) result = clean + " (" + i + ")";
            return result;
        }
    }
}
