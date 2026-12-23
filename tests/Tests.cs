using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RespaldoContable;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.6.2")]

static class Tests
{
    static int failed;
    static int passed;
    static string root;

    static void Check(bool ok, string what)
    {
        if (ok) passed++;
        else { failed++; Console.WriteLine("  FALLA: " + what); }
    }

    static string Dir(string name)
    {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(BackupEngine.L(path));
        return path;
    }

    static void Write(string path, string content, int ageMinutes)
    {
        Directory.CreateDirectory(BackupEngine.L(Path.GetDirectoryName(path)));
        File.WriteAllText(BackupEngine.L(path), content, Encoding.UTF8);
        File.SetLastWriteTimeUtc(BackupEngine.L(path), DateTime.UtcNow.AddMinutes(-ageMinutes));
    }

    static string Read(string path) { return File.ReadAllText(BackupEngine.L(path), Encoding.UTF8); }
    static bool Exists(string path) { return File.Exists(BackupEngine.L(path)); }

    static BackupTask Task(string name, string source)
    {
        var t = new BackupTask { Name = name, Folder = name };
        t.Sources.Add(new SourceFolder { Path = source, Folder = Path.GetFileName(source) });
        return t;
    }

    static int Versions(string dest, string task)
    {
        string dir = Path.Combine(dest, task, BackupEngine.VersionsFolder);
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length : 0;
    }

    static int Temps(string dest)
    {
        return Directory.GetFiles(dest, "*.rc-tmp", SearchOption.AllDirectories).Length;
    }

    static void CopyAndVersions()
    {
        string src = Dir("Origen"), dst = Dir("Destino");
        Write(Path.Combine(src, "a.xlsx"), "uno", 60);
        Write(Path.Combine(src, "sub", "Informe año ñandú.docx"), "dos", 60);
        Write(Path.Combine(src, "~$a.xlsx"), "bloqueo de Office", 60);
        var task = Task("T1", src);
        var engine = new BackupEngine();

        RunResult r = engine.Run(task, dst);
        string copy = Path.Combine(dst, "T1", "Origen", "a.xlsx");
        Check(r.Status == RunStatus.Ok && r.Copied == 2, "copia inicial (copió " + r.Copied + " " + string.Join(";", r.Problems) + ")");
        Check(Read(copy) == "uno", "contenido copiado");
        Check(Read(Path.Combine(dst, "T1", "Origen", "sub", "Informe año ñandú.docx")) == "dos", "tildes y ñ");
        Check(!Exists(Path.Combine(dst, "T1", "Origen", "~$a.xlsx")), "omite archivos ~$");

        r = engine.Run(task, dst);
        Check(r.Copied == 0 && r.Unchanged == 2, "segunda pasada no copia nada");

        Write(Path.Combine(src, "a.xlsx"), "uno modificado", 1);
        r = engine.Run(task, dst);
        Check(r.Copied == 1 && Read(copy) == "uno modificado", "copia el modificado");
        Check(Versions(dst, "T1") == 1, "crea una versión");

        File.Delete(Path.Combine(src, "a.xlsx"));
        r = engine.Run(task, dst);
        string deleted = Path.Combine(dst, "T1", BackupEngine.DeletedFolder, "Origen", "a.xlsx");
        Check(r.Status == RunStatus.Ok && r.Deleted == 1 && !Exists(copy) && Read(deleted) == "uno modificado", "lo borrado pasa a _Borrados");
        Check(engine.Run(task, dst).Deleted == 0, "no se vuelve a mover");

        Write(Path.Combine(src, "a.xlsx"), "otro contenido", 0);
        engine.Run(task, dst);
        File.Delete(Path.Combine(src, "a.xlsx"));
        Check(new BackupEngine { ScanOnly = true }.Run(task, dst).Deleted == 1 && Exists(copy), "el cálculo previo cuenta los borrados sin moverlos");
        engine.Run(task, dst);
        Check(Read(deleted) == "uno modificado" && Directory.GetFiles(Path.GetDirectoryName(deleted), "a (*).xlsx").Length == 1, "borrar dos veces conserva ambos");

        Directory.Move(Path.Combine(src, "sub"), Path.Combine(root, "guardada"));
        engine.Run(task, dst);
        Check(!Directory.Exists(Path.Combine(dst, "T1", "Origen", "sub")), "no quedan carpetas vacías");
        Directory.Move(Path.Combine(root, "guardada"), Path.Combine(src, "sub"));
        r = engine.Run(task, dst);
        Check(r.Moved == 1 && r.Copied == 0, "si reaparece, vuelve desde _Borrados sin copiarse");

        Directory.Move(src, src + "-fuera");
        r = engine.Run(task, dst);
        Check(r.Deleted == 0 && Exists(Path.Combine(dst, "T1", "Origen", "sub", "Informe año ñandú.docx")), "sin la carpeta de origen no se mueve nada");
    }

    static void Progress()
    {
        string src = Dir("Avance"), dst = Dir("AvanceDst");
        Write(Path.Combine(src, "grande.bin"), new string('x', 3 * 1024 * 1024), 5);
        Write(Path.Combine(src, "chico.txt"), "hola", 5);
        Write(Path.Combine(src, "ocupado.xlsx"), "abierto", 5);
        var task = Task("T", src);
        var engine = new BackupEngine();
        using (new FileStream(Path.Combine(src, "ocupado.xlsx"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            engine.Run(task, dst);
        ProgressSnapshot p = engine.Status.Read(0);
        Check(!p.Scanning && p.TotalFiles == 3 && p.DoneFiles == 3, "cuenta los archivos");
        Check(p.Fraction == 1 && p.DoneBytes == p.TotalBytes, "la barra llega al 100 % aunque uno falle");
        Check(p.LogTotal == 3 && p.Log.Count(l => l.StartsWith("✔")) == 2 && p.Log.Count(l => l.StartsWith("✖")) == 1, "detalle por archivo");
        Check(engine.Status.Read(2).Log.Count == 1, "solo entrega las líneas nuevas");
    }

    static void Exclusions()
    {
        string src = Dir("Docs"), dst = Dir("DocsDst");
        Write(Path.Combine(src, "raiz.txt"), "r", 5);
        Write(Path.Combine(src, "Contabilidad", "a.txt"), "a", 5);
        Write(Path.Combine(src, "Juegos", "b.txt"), "b", 5);
        Write(Path.Combine(src, "Contabilidad", "Borradores", "c.txt"), "c", 5);
        var task = Task("T", src);
        task.Sources[0].Excluded = new List<string> { "juegos", "Contabilidad\\Borradores" };
        RunResult r = new BackupEngine().Run(task, dst);
        string copies = Path.Combine(dst, "T", "Docs");
        Check(r.Status == RunStatus.Ok && r.Copied == 2, "copia solo lo marcado (copió " + r.Copied + ")");
        Check(!Directory.Exists(Path.Combine(copies, "Juegos")) && !Directory.Exists(Path.Combine(copies, "Contabilidad", "Borradores")), "omite las carpetas desmarcadas");

        Write(Path.Combine(src, "Nueva", "d.txt"), "d", 5);
        Check(new BackupEngine().Run(task, dst).Copied == 1, "las carpetas nuevas se copian");
        task.Sources[0].Excluded.Add("Contabilidad");
        new BackupEngine().Run(task, dst);
        Check(Exists(Path.Combine(copies, "Contabilidad", "a.txt")), "desmarcar no borra copias anteriores");
        Check(Store.Clone(task).Sources[0].Excluded.Count == 3, "las exclusiones se guardan");
    }

    static void ScanAndPause()
    {
        string src = Dir("Scan"), dst = Dir("ScanDst");
        Write(Path.Combine(src, "a.txt"), "12345", 5);
        Write(Path.Combine(src, "b.txt"), "123", 5);
        var task = Task("T", src);
        RunResult r = new BackupEngine { ScanOnly = true }.Run(task, dst);
        Check(r.Copied == 2 && r.Found == 2 && r.Bytes == r.FoundBytes && r.Bytes > 0, "calcula lo que se va a copiar");
        Check(!Directory.EnumerateFileSystemEntries(dst).Any(), "calcular no escribe nada");

        int calls = 0;
        var stop = new BackupEngine { Cancelled = () => ++calls > 4 };
        Check(stop.Run(task, dst).Status == RunStatus.Cancelled && Temps(dst) == 0, "detener no deja temporales");
        Check(new BackupEngine().Run(task, dst).Status == RunStatus.Ok, "al reanudar se completa");

        var store = new Store(Dir("datos-pausa"));
        task.Paused = true;
        task.Dest = new Destination { VolumeId = "", LastPath = dst };
        store.Config.Tasks.Add(task);
        var scheduler = new Scheduler(store);
        Check(scheduler.Execute(new Job { TaskId = task.Id, Reason = "Pendiente" }) == null, "pausada no copia sola");
        Check(scheduler.Execute(new Job { TaskId = task.Id, Reason = "Manual" }) != null, "pausada sí copia a mano");
    }

    static void Renames()
    {
        string src = Dir("Ren"), dst = Dir("RenDst");
        Write(Path.Combine(src, "Juego", "datos.bin"), "contenido del juego", 30);
        Write(Path.Combine(src, "Juego", "sub", "nivel.dat"), "nivel uno", 30);
        Write(Path.Combine(src, "Otros", "nota.txt"), "nota vieja", 90);
        var task = Task("T", src);
        var engine = new BackupEngine();
        engine.Run(task, dst);
        Write(Path.Combine(src, "Juego", "datos.bin"), "contenido del juego, editado", 10);
        engine.Run(task, dst);
        string copies = Path.Combine(dst, "T", "Ren");
        string versions = Path.Combine(dst, "T", BackupEngine.VersionsFolder, "Ren");

        Directory.Move(Path.Combine(src, "Juego"), Path.Combine(src, "Juego 2026"));
        RunResult scan = new BackupEngine { ScanOnly = true }.Run(task, dst);
        Check(scan.Moved == 2 && scan.Copied == 0, "el cálculo previo detecta el cambio de nombre");
        RunResult r = new BackupEngine().Run(task, dst);
        Check(r.Status == RunStatus.Ok && r.Moved == 2 && r.Copied == 0, "renombrar no vuelve a copiar (" + r.Summary() + ")");
        Check(!Directory.Exists(Path.Combine(copies, "Juego")) && Exists(Path.Combine(copies, "Juego 2026", "sub", "nivel.dat")), "la copia cambia de nombre");
        Check(Directory.GetFiles(Path.Combine(versions, "Juego 2026")).Length == 1 && !Directory.Exists(Path.Combine(versions, "Juego")), "las versiones lo acompañan");

        Directory.Move(Path.Combine(src, "Juego 2026"), Path.Combine(src, "Otros", "Juego 2026"));
        r = new BackupEngine().Run(task, dst);
        Check(r.Moved == 2 && r.Copied == 0 && Exists(Path.Combine(copies, "Otros", "Juego 2026", "datos.bin"))
            && !Directory.Exists(Path.Combine(copies, "Juego 2026")), "mover dentro de otra carpeta");

        // Borrado: la copia se queda. Uno nuevo con igual tamaño y fecha pero otro contenido no la mueve.
        DateTime when = File.GetLastWriteTimeUtc(Path.Combine(src, "Otros", "nota.txt"));
        File.Delete(Path.Combine(src, "Otros", "nota.txt"));
        Write(Path.Combine(src, "otra.txt"), "nota NUEVA", 0);
        File.SetLastWriteTimeUtc(Path.Combine(src, "otra.txt"), when);
        r = new BackupEngine().Run(task, dst);
        Check(r.Copied == 1 && r.Moved == 0 && Read(Path.Combine(dst, "T", BackupEngine.DeletedFolder, "Ren", "Otros", "nota.txt")) == "nota vieja", "compara el contenido antes de mover");

        // Una copia (no un cambio de nombre) conserva las dos.
        File.Copy(Path.Combine(src, "otra.txt"), Path.Combine(src, "duplicada.txt"));
        r = new BackupEngine().Run(task, dst);
        Check(r.Copied == 1 && r.Moved == 0 && Exists(Path.Combine(copies, "otra.txt")), "un duplicado real sí se copia");
    }

    static void Migration()
    {
        string old = Dir("vieja"), now = Path.Combine(root, "nueva");
        var store = new Store(old);
        store.Config.Tasks.Add(Task("Documentos", Dir("m")));
        store.Save();
        Store.Migrate(old, now);
        Check(new Store(now).Config.Tasks.Count == 1, "el cambio de nombre conserva las tareas");
        var changed = new Store(now);
        changed.Config.Tasks.Clear();
        changed.Save();
        Store.Migrate(old, now);
        Check(new Store(now).Config.Tasks.Count == 0, "no pisa la configuración nueva");
    }

    static void Retention()
    {
        string src = Dir("Ret"), dst = Dir("RetDst");
        var task = Task("T", src);
        DateTime clock = new DateTime(2026, 1, 1, 9, 0, 0);
        var engine = new BackupEngine { KeepVersions = 3, KeepDailyDays = 30, Now = () => clock };
        string file = Path.Combine(src, "libro.xlsx");

        // 3 dias, 5 guardados por dia: 14 versiones, todas dentro del plazo
        int n = 0;
        for (int day = 0; day < 3; day++)
            for (int i = 0; i < 5; i++)
            {
                clock = new DateTime(2026, 1, 1 + day, 9, i, 0);
                Write(file, "v" + (++n), 1000 - n * 5);
                engine.Run(task, dst);
            }
        Check(Versions(dst, "T") == 14, "dentro del plazo se conservan todas (hay " + Versions(dst, "T") + ")");

        clock = new DateTime(2026, 6, 1, 9, 0, 0);
        engine.Run(task, dst);
        Check(Versions(dst, "T") == 3, "al vencer quedan 3 aunque el archivo no cambie (hay " + Versions(dst, "T") + ")");

        engine.KeepDailyDays = 0;
        engine.KeepVersions = 1;
        engine.Run(task, dst);
        Check(Versions(dst, "T") == 1, "con 0 días solo quedan las más recientes");
    }

    static void LockedAndInterrupted()
    {
        string src = Dir("Lock"), dst = Dir("LockDst");
        string file = Path.Combine(src, "abierto.xlsx");
        Write(file, "bueno", 60);
        var task = Task("T", src);
        var engine = new BackupEngine();
        engine.Run(task, dst);
        string copy = Path.Combine(dst, "T", "Lock", "abierto.xlsx");

        Write(file, "cambio nuevo", 1);
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            RunResult r = engine.Run(task, dst);
            Check(r.Status == RunStatus.Pending && r.Copied == 0, "archivo en uso queda pendiente");
            Check(Read(copy) == "bueno", "la copia anterior sigue intacta");
        }

        engine.BeforeCommit = s => { throw new IOException("corte simulado"); };
        RunResult broken = engine.Run(task, dst);
        Check(broken.Status == RunStatus.Pending && Read(copy) == "bueno", "copia interrumpida no daña la anterior");
        Check(Temps(dst) == 0 && Versions(dst, "T") == 0, "no quedan temporales ni versiones falsas");

        engine.BeforeCommit = s => { };
        Check(engine.Run(task, dst).Status == RunStatus.Ok && Read(copy) == "cambio nuevo", "se recupera al reintentar");

        engine.FreeSpace = p => 10;
        Write(file, "sin espacio", 0);
        RunResult full = engine.Run(task, dst);
        Check(full.Status == RunStatus.DiskFull && Read(copy) == "cambio nuevo", "disco lleno");

        var gone = Task("T", Path.Combine(root, "no-existe"));
        Check(new BackupEngine().Run(gone, dst).Status == RunStatus.Pending, "origen ausente no cuenta como éxito");

        var nested = Task("T", src);
        Check(new BackupEngine().Run(nested, src).Status == RunStatus.Error, "destino dentro del origen");
    }

    static void LongPaths()
    {
        string src = Dir("Largo"), dst = Dir("LargoDst");
        string deep = src;
        for (int i = 0; i < 8; i++) deep = Path.Combine(deep, "carpeta_con_un_nombre_bastante_largo_" + i);
        Write(Path.Combine(deep, "archivo.pdf"), "profundo", 5);
        var task = Task("T", src);
        RunResult r = new BackupEngine().Run(task, dst);
        Check(r.Status == RunStatus.Ok && r.Copied == 1, "rutas de más de 260 caracteres: " + string.Join(";", r.Problems));
    }

    static void Disks()
    {
        string src = Dir("Disc"), diskA = Dir("discoA"), diskB = Dir("discoB"), otherDisk = Dir("usb-ajena");
        Write(Path.Combine(src, "a.pdf"), "dato", 30);

        var connected = new List<VolumeInfo>();
        Func<List<VolumeInfo>> real = Volumes.List;
        Volumes.List = () => connected;
        try
        {
            var a = new VolumeInfo { Root = diskA + "\\", Id = "AAAA0001", Label = "A", Free = 1L << 40 };
            var b = new VolumeInfo { Root = diskB + "\\", Id = "BBBB0002", Label = "B", Free = 1L << 40 };
            var store = new Store(Dir("datos"));
            var t1 = Task("Uno", src);
            var t2 = Task("Dos", src);
            foreach (var t in new[] { t1, t2 })
            {
                t.Dest = new Destination { VolumeId = "AAAA0001", VolumeLabel = "A", RelativePath = "copias", LastPath = diskA + "\\copias" };
                store.Config.Tasks.Add(t);
            }
            var scheduler = new Scheduler(store);

            RunResult r = scheduler.Execute(new Job { TaskId = t1.Id, Reason = "Manual" });
            Check(r.Status == RunStatus.NoDisk && store.Find(t1.Id).Pending, "disco ausente deja pendiente");

            connected.Add(new VolumeInfo { Root = otherDisk + "\\", Id = "CCCC0003", Label = "ajena", Free = 1L << 40 });
            r = scheduler.Execute(new Job { TaskId = t1.Id, Reason = "Pendiente" });
            Check(r.Status == RunStatus.NoDisk && !Directory.EnumerateFileSystemEntries(otherDisk).Any(), "no copia a una USB distinta");

            connected.Add(a);
            foreach (var t in new[] { t1, t2 }) scheduler.Execute(new Job { TaskId = t.Id, Reason = "Manual" });
            Check(Exists(diskA + "\\copias\\Uno\\Disc\\a.pdf") && Exists(diskA + "\\copias\\Dos\\Disc\\a.pdf"), "copia al disco asociado");

            // Copia unica en otro disco: no altera la tarea
            connected.Add(b);
            Write(Path.Combine(src, "nuevo.pdf"), "n", 0);
            store.Find(t1.Id).Pending = true;
            long last = store.Find(t1.Id).LastSuccess;
            string before = store.Find(t1.Id).Dest.Describe();
            r = scheduler.Execute(new Job { TaskId = t1.Id, Reason = "Copia en otro disco", OtherFolder = diskB });
            var after = store.Find(t1.Id);
            Check(r.Copied == 2 && Exists(diskB + "\\Uno\\Disc\\nuevo.pdf"), "copia única completa");
            Check(after.Pending && after.LastSuccess == last && after.Dest.Describe() == before, "la copia única no cambia la tarea");
            Check(!Exists(diskA + "\\copias\\Uno\\Disc\\nuevo.pdf"), "el disco habitual sigue pendiente");

            // Cambio de disco en varias tareas
            connected.Remove(a);
            foreach (var t in new[] { t1, t2 })
                store.Find(t.Id).Dest = new Destination { VolumeId = "BBBB0002", VolumeLabel = "B", RelativePath = "nuevas", LastPath = diskB + "\\nuevas" };
            foreach (var t in new[] { t1, t2 })
            {
                r = scheduler.Execute(new Job { TaskId = t.Id, Reason = "Manual" });
                Check(r.Status == RunStatus.Ok && r.Copied == 2, "primera copia completa al disco nuevo");
            }
            Check(Exists(diskA + "\\copias\\Uno\\Disc\\a.pdf"), "el disco anterior queda intacto");

            // La letra cambia pero el identificador no
            connected.Clear();
            string moved = Path.Combine(root, "discoB-otra-letra");
            Directory.Move(diskB, moved);
            connected.Add(new VolumeInfo { Root = moved + "\\", Id = "BBBB0002", Label = "B", Free = 1L << 40 });
            r = scheduler.Execute(new Job { TaskId = t1.Id, Reason = "Manual" });
            Check(r.Status == RunStatus.Ok && r.Copied == 0, "reconoce el disco aunque cambie la letra");

            var reloaded = new Store(store.Dir);
            Check(reloaded.Config.Tasks.Count == 2 && reloaded.Find(t1.Id).Dest.VolumeId == "BBBB0002", "la configuración se guarda");
            Check(reloaded.ReadHistory(100).Count > 0, "hay historial");
            File.WriteAllText(Path.Combine(store.Dir, "config.json"), "{ roto");
            var recovered = new Store(store.Dir);
            Check(recovered.Config.Tasks.Count == 2 && recovered.LoadWarning != null, "recupera configuración dañada");
        }
        finally { Volumes.List = real; }
    }

    static void PowerCut()
    {
        string src = Dir("Apagon"), dst = Dir("ApagonDst");
        Write(Path.Combine(src, "bueno.txt"), "dato", 30);
        var task = Task("T", src);
        string left = Path.Combine(dst, "T", "Apagon", "viejo.bak.rc-tmp");
        Write(left, "a medias", 0);
        new BackupEngine().Run(task, dst);
        Check(!Exists(left) && Temps(dst) == 0, "limpia los temporales que dejó un apagón");

        using (var big = new FileStream(Path.Combine(src, "grande.bin"), FileMode.Create)) big.SetLength(300L << 20);
        string data = Dir("datos-apagon");
        var store = new Store(data);
        task.Dest = Volumes.Describe(dst);
        store.Config.Tasks.Add(task);
        store.Save();
        var scheduler = new Scheduler(store);
        scheduler.Start();
        scheduler.CopyNow(task.Id);
        bool noted = false;
        for (int i = 0; i < 2000 && !noted; i++)
        {
            System.Threading.Thread.Sleep(5);
            if (scheduler.RunningTaskId == null) continue;
            try { noted = new Store(data).Config.Tasks[0].Pending; }
            catch (IOException) { }
        }
        Check(noted, "una copia manual en curso queda anotada como pendiente en el disco");
        scheduler.Dispose();
        for (int i = 0; i < 2000 && scheduler.RunningTaskId != null; i++) System.Threading.Thread.Sleep(5);
    }

    static void PurgeDeleted()
    {
        string src = Dir("Pur"), dst = Dir("PurDst");
        string file = Path.Combine(src, "sub", "viejo.txt");
        Write(file, "uno", 60 * 24 * 400);   // modificado hace mas de un año
        Write(Path.Combine(src, "queda.txt"), "x", 30);
        var task = Task("T", src);
        DateTime clock = new DateTime(2026, 1, 1, 9, 0, 0);
        var engine = new BackupEngine { Now = () => clock, KeepDeletedDays = 30 };
        engine.Run(task, dst);
        Write(file, "dos", 60 * 24 * 399);
        engine.Run(task, dst);
        File.Delete(file);
        engine.Run(task, dst);
        string gone = Path.Combine(dst, "T", BackupEngine.DeletedFolder, "Pur", "sub", "viejo.txt");
        Check(Exists(gone), "recién borrado se conserva aunque el archivo sea antiguo");

        clock = clock.AddDays(29);
        engine.Run(task, dst);
        Check(Exists(gone), "dentro del plazo sigue");

        clock = clock.AddDays(2);
        engine.KeepDeletedDays = 0;
        Check(engine.Run(task, dst).Purged == 0 && Exists(gone), "con 0 nunca se elimina");

        engine.KeepDeletedDays = 30;
        var scan = new BackupEngine { Now = () => clock, KeepDeletedDays = 30, ScanOnly = true }.Run(task, dst);
        Check(scan.Purged == 1 && Exists(gone), "el cálculo previo avisa sin borrar");
        RunResult r = engine.Run(task, dst);
        Check(r.Purged == 1 && !Exists(gone) && Versions(dst, "T") == 0, "vencido el plazo se elimina con sus versiones");
        Check(!Directory.Exists(Path.GetDirectoryName(gone)) && Exists(Path.Combine(dst, "T", "Pur", "queda.txt")), "no toca lo que sigue en el PC");
    }

    static void Schedules()
    {
        // 2026-12-21 es lunes
        var t = new BackupTask { Scheduled = true, Daily = true, Hour = 17, Minute = 0 };
        t.ScheduleMark = new DateTime(2026, 12, 18, 17, 0, 1).ToUniversalTime().Ticks;  // viernes
        Check(!Schedule.IsDue(t, new DateTime(2026, 12, 20, 20, 0, 0)), "no corre el fin de semana");
        Check(!Schedule.IsDue(t, new DateTime(2026, 12, 21, 16, 59, 0)), "no corre antes de la hora");
        Check(Schedule.IsDue(t, new DateTime(2026, 12, 21, 17, 1, 0)), "corre a la hora");
        Check(Schedule.IsDue(t, new DateTime(2026, 12, 22, 8, 0, 0)), "recupera el horario perdido");

        t.Daily = false;
        t.IntervalHours = 4;
        DateTime mark = new DateTime(t.ScheduleMark, DateTimeKind.Utc).ToLocalTime();
        Check(!Schedule.IsDue(t, mark.AddHours(3)), "intervalo: aún no");
        Check(Schedule.IsDue(t, mark.AddHours(4).AddMinutes(1)), "intervalo: toca");

        Check(Store.SafeName("Contabilidad: 2026?", new string[0]) == "Contabilidad_ 2026_", "nombre de carpeta válido");
        Check(Store.SafeName("Docs", new[] { "docs" }) == "Docs (2)", "nombres repetidos");
    }

    static int Main()
    {
        root = Path.Combine(Path.GetTempPath(), "rc-pruebas-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(root);
        try
        {
            foreach (Action test in new Action[] { CopyAndVersions, Exclusions, ScanAndPause, PowerCut, PurgeDeleted, Migration, Renames, Progress, Retention, LockedAndInterrupted, LongPaths, Disks, Schedules })
            {
                Console.WriteLine(test.Method.Name);
                try { test(); }
                catch (Exception ex) { failed++; Console.WriteLine("  EXCEPCIÓN: " + ex); }
            }
        }
        finally
        {
            try { Directory.Delete(BackupEngine.L(root), true); }
            catch (Exception) { Console.WriteLine("No se pudo borrar " + root); }
        }
        Console.WriteLine(passed + " correctas, " + failed + " fallidas");
        return failed == 0 ? 0 : 1;
    }
}
