using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RespaldoContable
{
    public enum RunStatus { Ok, Pending, NoDisk, DiskFull, Error, Cancelled }

    public class RunResult
    {
        public RunStatus Status = RunStatus.Ok;
        public int Copied;
        public int Moved;            // renombrados o movidos: se reubican sin volver a copiar
        public int Unchanged;
        public int Deleted;          // borrados en el PC: su copia pasa a _Borrados
        public int Purged;           // eliminados de _Borrados porque vencio su plazo
        public int Changes { get { return Copied + Moved + Deleted + Purged; } }
        public long Bytes;
        public int Found;            // archivos en las carpetas de origen
        public long FoundBytes;
        public List<string> CopiedFiles = new List<string>();
        public List<string> Problems = new List<string>();

        public string Summary()
        {
            if (Status == RunStatus.NoDisk) return "El disco de destino no está conectado";
            if (Status == RunStatus.Cancelled) return "Copia detenida";
            var parts = new List<string>();
            if (Copied > 0) parts.Add(Copied + " archivo(s) copiados");
            if (Moved > 0) parts.Add(Moved + " archivo(s) reubicados");
            if (Deleted > 0) parts.Add(Deleted + " movido(s) a _Borrados");
            if (Purged > 0) parts.Add(Purged + " eliminado(s) de _Borrados por antigüedad");
            string text = parts.Count == 0 ? "Sin cambios" : string.Join(", ", parts);
            if (Status == RunStatus.DiskFull) return "Disco lleno. " + text;
            if (Problems.Count > 0) return text + ", " + Problems.Count + " pendiente(s) o con error";
            return text;
        }
    }

    public class ProgressSnapshot
    {
        public bool Scanning;
        public int Scanned, TotalFiles, DoneFiles;
        public long TotalBytes, DoneBytes;
        public string Current;
        public double Fraction;      // 0 a 1
        public TimeSpan Elapsed;     // desde que empezo a copiar
        public int LogTotal;         // lineas agregadas desde el inicio
        public List<string> Log;     // las ultimas lineas
    }

    // Avance de una copia. Lo escribe el hilo que copia y lo lee la interfaz.
    public class CopyProgress
    {
        const int MaxLog = 1000;
        readonly object sync = new object();
        readonly List<string> log = new List<string>();
        readonly System.Diagnostics.Stopwatch clock = new System.Diagnostics.Stopwatch();
        bool scanning = true;
        int scanned, totalFiles, doneFiles, logTotal;
        long totalBytes, work, fileStart, fileSize;
        string current;

        public void Found() { lock (sync) scanned++; }

        public void Plan(int files, long bytes)
        {
            lock (sync) { scanning = false; totalFiles = files; totalBytes = bytes; clock.Start(); }
        }

        public void Begin(string file, long size)
        {
            lock (sync) { current = file; fileStart = work; fileSize = size; }
        }

        // Cada byte cuenta dos veces: al copiarlo y al verificarlo.
        public void Advance(int bytes)
        {
            lock (sync) work = Math.Min(work + bytes, fileStart + 2 * fileSize);
        }

        public void End(string line)
        {
            lock (sync)
            {
                work = fileStart + 2 * fileSize;
                doneFiles++;
                current = null;
                Add(line);
            }
        }

        public void Note(string line) { lock (sync) Add(line); }

        void Add(string line)
        {
            log.Add(line);
            logTotal++;
            if (log.Count > MaxLog) log.RemoveAt(0);
        }

        public bool HasLog { get { lock (sync) return logTotal > 0; } }

        // newerThan: cuantas lineas ya se leyeron; solo devuelve las nuevas.
        public ProgressSnapshot Read(int newerThan)
        {
            lock (sync)
            {
                int fresh = Math.Max(0, Math.Min(log.Count, logTotal - newerThan));
                return new ProgressSnapshot
                {
                    Scanning = scanning,
                    Scanned = scanned,
                    TotalFiles = totalFiles,
                    DoneFiles = doneFiles,
                    TotalBytes = totalBytes,
                    DoneBytes = work / 2,
                    Current = current,
                    Fraction = totalBytes > 0 ? Math.Min(1, work / (2.0 * totalBytes))
                        : totalFiles > 0 ? doneFiles / (double)totalFiles : 0,
                    Elapsed = clock.Elapsed,
                    LogTotal = logTotal,
                    Log = log.GetRange(log.Count - fresh, fresh)
                };
            }
        }
    }

    public class BackupEngine
    {
        public const string VersionsFolder = "_Versiones";
        public const string DeletedFolder = "_Borrados";
        const string TempSuffix = ".rc-tmp";
        const long Margin = 20L * 1024 * 1024;
        const string StampFormat = "yyyyMMdd-HHmmss-fff";

        public int KeepVersions = 3;
        public int KeepDailyDays = 7;
        public int KeepDeletedDays;  // 0 = lo de _Borrados no se elimina nunca
        public Func<bool> Cancelled = () => false;
        public CopyProgress Status = new CopyProgress();
        public bool ScanOnly;        // solo calcular lo que se copiaria, sin escribir nada
        public Func<string, long> FreeSpace = RealFreeSpace;
        public Action<string> BeforeCommit = s => { };  // usado por las pruebas
        public Func<DateTime> Now = () => DateTime.Now;

        static long RealFreeSpace(string path)
        {
            VolumeInfo v = Volumes.Of(path);
            return v == null ? long.MaxValue : v.Free;
        }

        // Prefijo de rutas largas.
        public static string L(string path)
        {
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path.Substring(2);
            return @"\\?\" + path;
        }

        public static bool IsInside(string child, string parent)
        {
            string c = Path.GetFullPath(child).TrimEnd('\\') + "\\";
            string p = Path.GetFullPath(parent).TrimEnd('\\') + "\\";
            return c.StartsWith(p, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool Skip(string name)
        {
            return name.StartsWith("~$", StringComparison.Ordinal)
                || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)
                || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
                || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);
        }

        public RunResult Run(BackupTask task, string destRoot)
        {
            var result = new RunResult();
            if (destRoot == null) { result.Status = RunStatus.NoDisk; return result; }

            string taskRoot = Path.Combine(destRoot, task.Folder);
            foreach (SourceFolder source in task.Sources)
            {
                if (IsInside(taskRoot, source.Path) || IsInside(source.Path, taskRoot))
                {
                    result.Status = RunStatus.Error;
                    result.Problems.Add("El destino y el origen no pueden estar uno dentro del otro: " + source.Path);
                    return result;
                }
            }

            try { if (!ScanOnly) Directory.CreateDirectory(L(taskRoot)); }
            catch (Exception ex)
            {
                result.Status = RunStatus.Error;
                result.Problems.Add("No se pudo crear la carpeta de destino: " + ex.Message);
                return result;
            }
            if (!ScanOnly) RemoveLeftovers(taskRoot);

            // Primero se averigua que hay que copiar, para poder mostrar el avance.
            var queue = new List<PendingFile>();
            foreach (SourceFolder source in task.Sources)
            {
                if (!Directory.Exists(L(source.Path)))
                {
                    result.Problems.Add("No existe la carpeta de origen: " + source.Path);
                    continue;
                }

                var excluded = new HashSet<string>(source.Excluded ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                var pendingDirs = new Stack<string>();
                pendingDirs.Push("");
                while (pendingDirs.Count > 0)
                {
                    string rel = pendingDirs.Pop();
                    string dir = rel.Length == 0 ? source.Path : Path.Combine(source.Path, rel);
                    FileSystemInfo[] entries;
                    try { entries = new DirectoryInfo(L(dir)).GetFileSystemInfos(); }
                    catch (Exception ex) { result.Problems.Add(dir + ": " + ex.Message); continue; }

                    foreach (FileSystemInfo entry in entries)
                    {
                        if (Cancelled()) { result.Status = RunStatus.Cancelled; return result; }
                        string childRel = rel.Length == 0 ? entry.Name : Path.Combine(rel, entry.Name);

                        if ((entry.Attributes & FileAttributes.Directory) != 0)
                        {
                            // Los enlaces y uniones se omiten para no entrar en ciclos.
                            if ((entry.Attributes & FileAttributes.ReparsePoint) == 0
                                && !entry.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
                                && !entry.Name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)
                                && !excluded.Contains(childRel))
                                pendingDirs.Push(childRel);
                            continue;
                        }

                        if (Skip(entry.Name)) continue;
                        var file = (FileInfo)entry;
                        string shown = Path.Combine(source.Folder, childRel);
                        try
                        {
                            Status.Found();
                            result.Found++;
                            result.FoundBytes += file.Length;
                            string target = Path.Combine(taskRoot, source.Folder, childRel);
                            if (UpToDate(file, target)) { result.Unchanged++; continue; }
                            queue.Add(new PendingFile
                            {
                                Source = Path.Combine(source.Path, childRel),
                                Target = target,
                                VersionDir = Path.Combine(taskRoot, VersionsFolder, source.Folder, rel),
                                Shown = shown,
                                Length = file.Length
                            });
                        }
                        catch (Exception ex) { result.Problems.Add(shown + ": " + ex.Message); }
                    }
                }
            }

            Status.Plan(queue.Count, queue.Sum(f => f.Length));
            foreach (string problem in result.Problems) Status.Note("✖  " + problem);
            var orphans = FindOrphans(task, taskRoot, queue);
            if (ScanOnly)
            {
                // Sin leer el contenido: se cuentan como reubicados los que coinciden en tamaño y fecha.
                int relocated = 0;
                foreach (PendingFile file in queue)
                {
                    Orphan match = Candidates(orphans, file).FirstOrDefault();
                    if (match == null) { result.Copied++; result.Bytes += file.Length; continue; }
                    orphans[file.Length].Remove(match);
                    result.Moved++;
                    if (!match.Deleted) relocated++;
                }
                Sweep(task, taskRoot, new HashSet<long>(), result, false, null);
                result.Deleted = Math.Max(0, result.Deleted - relocated);
                PurgeDeleted(task, taskRoot, new HashSet<string>(), result, false);
                return result;
            }

            var failedSizes = new HashSet<long>();
            bool diskFull = false;
            foreach (PendingFile file in queue)
            {
                if (Cancelled()) { result.Status = RunStatus.Cancelled; return result; }
                Status.Begin(file.Shown, file.Length);
                try
                {
                    string from = Relocate(orphans, file);
                    if (from != null)
                    {
                        result.Moved++;
                        if (result.CopiedFiles.Count < 100) result.CopiedFiles.Add(file.Shown + "  (antes: " + from + ")");
                        Status.End("↪  " + file.Shown + "   (antes: " + from + ")");
                        continue;
                    }
                    if (FreeSpace(destRoot) < file.Length + Margin)
                    {
                        diskFull = true;
                        failedSizes.Add(file.Length);
                        Fail(result, file, "no hay espacio en el disco");
                        continue;
                    }
                    CopyOne(file.Source, file.Target, file.VersionDir);
                    result.Copied++;
                    result.Bytes += file.Length;
                    if (result.CopiedFiles.Count < 100) result.CopiedFiles.Add(file.Shown);
                    Status.End("✔  " + file.Shown + "   (" + Text.Size(file.Length) + ")");
                }
                catch (OperationCanceledException) { result.Status = RunStatus.Cancelled; return result; }
                catch (Exception ex)
                {
                    if (!Directory.Exists(L(taskRoot)))
                    {
                        result.Status = RunStatus.NoDisk;
                        return result;
                    }
                    int code = ex.HResult & 0xFFFF;
                    if (code == 112 || code == 39) diskFull = true;
                    failedSizes.Add(file.Length);
                    Fail(result, file, code == 32 || code == 33 ? "está en uso por otro programa" : ex.Message);
                }
            }

            // Al final, para que lo renombrado ya se haya reubicado.
            var fresh = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Sweep(task, taskRoot, failedSizes, result, true, fresh);
            PurgeDeleted(task, taskRoot, fresh, result, true);
            PruneAll(taskRoot);

            if (diskFull) result.Status = RunStatus.DiskFull;
            else if (result.Problems.Count > 0) result.Status = RunStatus.Pending;
            return result;
        }

        // Una copia cuyo original ya no esta en el PC: fue borrado, renombrado o movido.
        class Orphan
        {
            public string Copy, SourceRoot, VersionDir, Shown;
            public DateTime Modified;
            public bool Deleted;     // ya estaba en _Borrados
        }

        static bool Missing(string path)
        {
            try { File.GetAttributes(L(path)); return false; }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception) { return false; }  // sin permiso u otro fallo: no se toca
        }

        class CopyFile
        {
            public string Rel;
            public FileInfo File;
        }

        // Todos los archivos de una carpeta de copias, con su ruta relativa.
        List<CopyFile> Copies(string root, bool temps = false)
        {
            var result = new List<CopyFile>();
            if (!Directory.Exists(L(root))) return result;
            var pending = new Stack<string>();
            pending.Push("");
            while (pending.Count > 0 && !Cancelled())
            {
                string rel = pending.Pop();
                FileSystemInfo[] entries;
                try { entries = new DirectoryInfo(L(Path.Combine(root, rel))).GetFileSystemInfos(); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }

                foreach (FileSystemInfo entry in entries)
                {
                    string child = rel.Length == 0 ? entry.Name : Path.Combine(rel, entry.Name);
                    if ((entry.Attributes & FileAttributes.Directory) != 0) pending.Push(child);
                    else if (temps ? entry.Name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase) : !Skip(entry.Name)) result.Add(new CopyFile { Rel = child, File = (FileInfo)entry });
                }
            }
            return result;
        }

        // Archivos a medio escribir que dejo un apagon o un cierre forzado.
        void RemoveLeftovers(string taskRoot)
        {
            foreach (CopyFile left in Copies(taskRoot, true))
            {
                try { File.Delete(L(Path.Combine(taskRoot, left.Rel))); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // Solo se buscan si hay archivos nuevos, y solo entre los del mismo tamaño.
        Dictionary<long, List<Orphan>> FindOrphans(BackupTask task, string taskRoot, List<PendingFile> queue)
        {
            var found = new Dictionary<long, List<Orphan>>();
            var wanted = new HashSet<long>(queue.Where(f => f.Length > 0 && !File.Exists(L(f.Target))).Select(f => f.Length));
            if (wanted.Count == 0) return found;

            foreach (SourceFolder source in task.Sources)
            {
                // Si la carpeta de origen entera no esta (disco desconectado), no se mueve nada suyo.
                if (!Directory.Exists(L(source.Path))) continue;
                foreach (bool deleted in new[] { false, true })
                {
                    string root = deleted ? Path.Combine(taskRoot, DeletedFolder, source.Folder) : Path.Combine(taskRoot, source.Folder);
                    foreach (CopyFile copy in Copies(root))
                    {
                        long length = copy.File.Length;
                        // Lo que esta en _Borrados puede volver aunque su ruta original exista otra vez.
                        if (!wanted.Contains(length) || (!deleted && !Missing(Path.Combine(source.Path, copy.Rel)))) continue;

                        List<Orphan> list;
                        if (!found.TryGetValue(length, out list)) found[length] = list = new List<Orphan>();
                        list.Add(new Orphan
                        {
                            Copy = Path.Combine(root, copy.Rel),
                            SourceRoot = root,
                            VersionDir = Path.Combine(taskRoot, VersionsFolder, source.Folder, Path.GetDirectoryName(copy.Rel)),
                            Shown = Path.Combine(deleted ? DeletedFolder : "", source.Folder, copy.Rel),
                            Modified = copy.File.LastWriteTimeUtc,
                            Deleted = deleted
                        });
                    }
                }
            }
            return found;
        }

        // Lo que ya no esta en el PC pasa a _Borrados, con la misma estructura. move=false solo cuenta.
        void Sweep(BackupTask task, string taskRoot, HashSet<long> failedSizes, RunResult result, bool move, HashSet<string> fresh)
        {
            foreach (SourceFolder source in task.Sources)
            {
                if (!Directory.Exists(L(source.Path))) continue;
                string root = Path.Combine(taskRoot, source.Folder);
                foreach (CopyFile copy in Copies(root))
                {
                    if (Cancelled()) return;
                    if (!Missing(Path.Combine(source.Path, copy.Rel))) continue;
                    // Puede ser el nombre anterior de un archivo que aun no se pudo copiar.
                    if (failedSizes.Contains(copy.File.Length)) continue;
                    if (!move) { result.Deleted++; continue; }

                    string shown = Path.Combine(source.Folder, copy.Rel);
                    try
                    {
                        string from = Path.Combine(root, copy.Rel);
                        string target = Path.Combine(taskRoot, DeletedFolder, source.Folder, copy.Rel);
                        Directory.CreateDirectory(L(Path.GetDirectoryName(target)));
                        if (File.Exists(L(target)))
                            target = Path.Combine(Path.GetDirectoryName(target), Path.GetFileNameWithoutExtension(target)
                                + " (" + Now().ToString(StampFormat, CultureInfo.InvariantCulture) + ")" + Path.GetExtension(target));
                        File.Move(L(from), L(target));
                        RemoveEmpty(Path.GetDirectoryName(from), root);
                        fresh.Add(target.Substring(Path.Combine(taskRoot, DeletedFolder).Length + 1));
                        result.Deleted++;
                        if (result.CopiedFiles.Count < 100) result.CopiedFiles.Add(shown + "  (movido a _Borrados)");
                        Status.Note("→  " + shown + "   (borrado en el PC: movido a _Borrados)");
                    }
                    catch (IOException ex) { result.Problems.Add(shown + ": " + ex.Message); }
                    catch (UnauthorizedAccessException ex) { result.Problems.Add(shown + ": " + ex.Message); }
                }
            }
        }

        // Mismo tamaño y fecha; primero los que conservan el nombre.
        static IEnumerable<Orphan> Candidates(Dictionary<long, List<Orphan>> orphans, PendingFile file)
        {
            List<Orphan> list;
            if (!orphans.TryGetValue(file.Length, out list) || File.Exists(L(file.Target))) return Enumerable.Empty<Orphan>();
            DateTime modified = File.GetLastWriteTimeUtc(L(file.Source));
            string name = Path.GetFileName(file.Target);
            return list.Where(o => Math.Abs((o.Modified - modified).TotalSeconds) <= 2)
                .OrderByDescending(o => string.Equals(Path.GetFileName(o.Copy), name, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        // Si el archivo "nuevo" es identico a una copia sin original, se mueve esa copia. Devuelve de donde.
        string Relocate(Dictionary<long, List<Orphan>> orphans, PendingFile file)
        {
            byte[] sourceHash = null;
            foreach (Orphan orphan in Candidates(orphans, file))
            {
                if (sourceHash == null) sourceHash = Hash(file.Source, FileShare.Read | FileShare.Delete);
                if (!Hash(orphan.Copy, FileShare.Read).SequenceEqual(sourceHash)) continue;

                Directory.CreateDirectory(L(Path.GetDirectoryName(file.Target)));
                File.Move(L(orphan.Copy), L(file.Target));
                orphans[file.Length].Remove(orphan);
                try
                {
                    MoveVersions(orphan, file);
                    RemoveEmpty(Path.GetDirectoryName(orphan.Copy), orphan.SourceRoot);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return orphan.Shown;
            }
            return null;
        }

        byte[] Hash(string path, FileShare share)
        {
            using (var input = new FileStream(L(path), FileMode.Open, FileAccess.Read, share, 1 << 16))
            using (var sha = SHA256.Create())
            {
                var buffer = new byte[1 << 20];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (Cancelled()) throw new OperationCanceledException();
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    Status.Advance(read);
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                return sha.Hash;
            }
        }

        static Regex VersionPattern(string name, string ext)
        {
            return new Regex("^" + Regex.Escape(name) + @"~(\d{8}-\d{6}-\d{3})" + Regex.Escape(ext) + "$", RegexOptions.IgnoreCase);
        }

        // Las versiones anteriores acompañan al archivo.
        static void MoveVersions(Orphan orphan, PendingFile file)
        {
            if (!Directory.Exists(L(orphan.VersionDir))) return;
            string name = Path.GetFileNameWithoutExtension(file.Target), ext = Path.GetExtension(file.Target);
            var pattern = VersionPattern(Path.GetFileNameWithoutExtension(orphan.Copy), Path.GetExtension(orphan.Copy));
            foreach (FileInfo version in new DirectoryInfo(L(orphan.VersionDir)).GetFiles())
            {
                Match m = pattern.Match(version.Name);
                if (!m.Success) continue;
                string moved = Path.Combine(file.VersionDir, name + "~" + m.Groups[1].Value + ext);
                Directory.CreateDirectory(L(file.VersionDir));
                if (!File.Exists(L(moved))) File.Move(version.FullName, L(moved));
            }
            string top = orphan.VersionDir;
            while (Path.GetFileName(Path.GetDirectoryName(top)) != VersionsFolder && Path.GetDirectoryName(top) != null)
                top = Path.GetDirectoryName(top);
            RemoveEmpty(orphan.VersionDir, top);
        }

        // Borra carpetas que quedaron vacias, sin pasar de la raiz indicada.
        static void RemoveEmpty(string dir, string root)
        {
            while (dir != null && dir.Length > root.Length && Directory.Exists(L(dir))
                && !Directory.EnumerateFileSystemEntries(L(dir)).Any())
            {
                Directory.Delete(L(dir));
                dir = Path.GetDirectoryName(dir);
            }
        }

        class PendingFile
        {
            public string Source, Target, VersionDir, Shown;
            public long Length;
        }

        void Fail(RunResult result, PendingFile file, string why)
        {
            result.Problems.Add(file.Shown + ": " + why);
            Status.End("✖  " + file.Shown + ": " + why);
        }

        static bool UpToDate(FileInfo source, string target)
        {
            var copy = new FileInfo(L(target));
            return copy.Exists
                && copy.Length == source.Length
                && Math.Abs((copy.LastWriteTimeUtc - source.LastWriteTimeUtc).TotalSeconds) <= 2;
        }

        void CopyOne(string source, string target, string versionDir)
        {
            string temp = target + TempSuffix;
            Directory.CreateDirectory(L(Path.GetDirectoryName(target)));
            try
            {
                long length;
                DateTime written;
                byte[] sourceHash;

                // FileShare.Read: si otro programa lo tiene abierto para escribir, falla y queda pendiente.
                using (var input = new FileStream(L(source), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16))
                using (var output = new FileStream(L(temp), FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                using (var sha = SHA256.Create())
                {
                    length = input.Length;
                    written = File.GetLastWriteTimeUtc(L(source));
                    var buffer = new byte[1 << 20];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (Cancelled()) throw new OperationCanceledException();
                        sha.TransformBlock(buffer, 0, read, null, 0);
                        output.Write(buffer, 0, read);
                        Status.Advance(read);
                    }
                    sha.TransformFinalBlock(buffer, 0, 0);
                    sourceHash = sha.Hash;
                    output.Flush(true);
                }

                using (var check = new FileStream(L(temp), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                using (var sha = SHA256.Create())
                {
                    var buffer = new byte[1 << 20];
                    int read;
                    while ((read = check.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (Cancelled()) throw new OperationCanceledException();
                        sha.TransformBlock(buffer, 0, read, null, 0);
                        Status.Advance(read);
                    }
                    sha.TransformFinalBlock(buffer, 0, 0);
                    if (!sha.Hash.SequenceEqual(sourceHash))
                        throw new IOException("la verificación falló, la copia no coincide con el original");
                }

                var after = new FileInfo(L(source));
                if (!after.Exists || after.Length != length || after.LastWriteTimeUtc != written)
                    throw new IOException("cambió mientras se copiaba");

                File.SetLastWriteTimeUtc(L(temp), written);
                BeforeCommit(source);
                Commit(temp, target, versionDir);
            }
            finally
            {
                try { if (File.Exists(L(temp))) File.Delete(L(temp)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // Revisa todas las versiones, para que venzan aunque el archivo no vuelva a cambiar.
        void PruneAll(string taskRoot)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string root = Path.Combine(taskRoot, VersionsFolder);
            var stamped = new Regex(@"^(.*)~\d{8}-\d{6}-\d{3}$");
            foreach (CopyFile version in Copies(root))
            {
                if (Cancelled()) return;
                Match m = stamped.Match(Path.GetFileNameWithoutExtension(version.Rel));
                if (!m.Success) continue;
                string dir = Path.Combine(root, Path.GetDirectoryName(version.Rel));
                string name = m.Groups[1].Value, ext = Path.GetExtension(version.Rel);
                if (!seen.Add(Path.Combine(dir, name + ext))) continue;
                try { Prune(dir, name, ext); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        // Anota desde cuando esta cada archivo en _Borrados (su fecha de modificacion no sirve:
        // es la del original) y elimina los que superan el plazo. delete=false solo cuenta.
        const string DatesFile = "_Borrados.fechas.txt";

        void PurgeDeleted(BackupTask task, string taskRoot, HashSet<string> fresh, RunResult result, bool delete)
        {
            if (Cancelled()) return;
            string list = Path.Combine(taskRoot, DatesFile);
            var known = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(L(list)))
                    foreach (string line in File.ReadAllLines(L(list), Encoding.UTF8))
                    {
                        string[] parts = line.Split('\t');
                        DateTime when;
                        if (parts.Length == 2 && DateTime.TryParseExact(parts[1], StampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out when))
                            known[parts[0]] = when;
                    }
            }
            catch (IOException) { return; }  // sin las fechas no se elimina nada

            string root = Path.Combine(taskRoot, DeletedFolder);
            var kept = new List<string>();
            foreach (CopyFile file in Copies(root))
            {
                if (Cancelled()) return;  // la lista queda como estaba
                DateTime since;
                // Lo que no esta anotado empieza a contar ahora.
                if (fresh.Contains(file.Rel) || !known.TryGetValue(file.Rel, out since)) since = Now();

                if (KeepDeletedDays > 0 && since < Now().AddDays(-KeepDeletedDays))
                {
                    if (!delete) { result.Purged++; continue; }
                    try
                    {
                        string path = Path.Combine(root, file.Rel);
                        File.SetAttributes(L(path), FileAttributes.Normal);
                        File.Delete(L(path));
                        result.Purged++;
                        Status.Note("✕  " + Path.Combine(DeletedFolder, file.Rel) + "   (eliminado: superó el plazo)");
                        DeleteVersions(taskRoot, file.Rel);
                        RemoveEmpty(Path.GetDirectoryName(path), root);
                        continue;
                    }
                    catch (IOException ex) { result.Problems.Add(file.Rel + ": " + ex.Message); }
                    catch (UnauthorizedAccessException ex) { result.Problems.Add(file.Rel + ": " + ex.Message); }
                }
                kept.Add(file.Rel + "\t" + since.ToString(StampFormat, CultureInfo.InvariantCulture));
            }

            if (!delete || (kept.Count == 0 && !File.Exists(L(list)))) return;
            try
            {
                string temp = list + TempSuffix;
                File.WriteAllLines(L(temp), kept, Encoding.UTF8);
                if (File.Exists(L(list))) File.Delete(L(list));
                File.Move(L(temp), L(list));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // Las versiones de un archivo eliminado se van con el, salvo que exista otra copia con su nombre.
        void DeleteVersions(string taskRoot, string rel)
        {
            if (File.Exists(L(Path.Combine(taskRoot, rel)))) return;
            string dir = Path.Combine(taskRoot, VersionsFolder, Path.GetDirectoryName(rel));
            if (!Directory.Exists(L(dir))) return;
            var pattern = VersionPattern(Path.GetFileNameWithoutExtension(rel), Path.GetExtension(rel));
            foreach (FileInfo version in new DirectoryInfo(L(dir)).GetFiles())
                if (pattern.IsMatch(version.Name)) version.Delete();
            RemoveEmpty(dir, Path.Combine(taskRoot, VersionsFolder));
        }

        void Commit(string temp, string target, string versionDir)
        {
            if (!File.Exists(L(target))) { File.Move(L(temp), L(target)); return; }

            string name = Path.GetFileNameWithoutExtension(target);
            string ext = Path.GetExtension(target);
            Directory.CreateDirectory(L(versionDir));
            DateTime stamp = Now();
            string version;
            do
            {
                version = Path.Combine(versionDir, name + "~" + stamp.ToString(StampFormat, CultureInfo.InvariantCulture) + ext);
                stamp = stamp.AddMilliseconds(1);
            } while (File.Exists(L(version)));

            File.SetAttributes(L(target), FileAttributes.Normal);
            File.Move(L(target), L(version));
            try { File.Move(L(temp), L(target)); }
            catch
            {
                File.Move(L(version), L(target));
                throw;
            }

            try { Prune(versionDir, name, ext); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // Conserva todas las versiones de los ultimos KeepDailyDays dias y, siempre, las N mas recientes.
        void Prune(string versionDir, string name, string ext)
        {
            var pattern = new Regex("^" + Regex.Escape(name) + @"~(\d{8}-\d{6}-\d{3})" + Regex.Escape(ext) + "$", RegexOptions.IgnoreCase);
            var versions = new List<KeyValuePair<DateTime, string>>();
            foreach (FileInfo file in new DirectoryInfo(L(versionDir)).GetFiles())
            {
                Match m = pattern.Match(file.Name);
                DateTime when;
                if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, StampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out when))
                    versions.Add(new KeyValuePair<DateTime, string>(when, file.FullName));
            }

            DateTime limit = Now().AddDays(-KeepDailyDays);
            int index = 0;
            foreach (var version in versions.OrderByDescending(v => v.Key))
            {
                bool keep = index < Math.Max(1, KeepVersions) || (KeepDailyDays > 0 && version.Key >= limit);
                index++;
                if (!keep) File.Delete(L(version.Value));
            }
        }
    }
}
