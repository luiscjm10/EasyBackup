using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace RespaldoContable
{
    public class VolumeInfo
    {
        public string Root;
        public string Id;
        public string Label;
        public long Free;
    }

    public static class Volumes
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool GetVolumeInformation(string root, StringBuilder label, int labelSize,
            out uint serial, out uint maxComponent, out uint flags, StringBuilder fs, int fsSize);

        // Se pueden sustituir en las pruebas para simular discos ausentes o distintos.
        public static Func<List<VolumeInfo>> List = ListReal;

        static List<VolumeInfo> ListReal()
        {
            var result = new List<VolumeInfo>();
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType == DriveType.Network || drive.DriveType == DriveType.CDRom) continue;
                    if (!drive.IsReady) continue;
                    var label = new StringBuilder(261);
                    var fs = new StringBuilder(261);
                    uint serial, max, flags;
                    if (!GetVolumeInformation(drive.RootDirectory.FullName, label, label.Capacity,
                            out serial, out max, out flags, fs, fs.Capacity)) continue;
                    result.Add(new VolumeInfo
                    {
                        Root = drive.RootDirectory.FullName,
                        Id = serial.ToString("X8"),
                        Label = label.ToString(),
                        Free = drive.AvailableFreeSpace
                    });
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return result;
        }

        public static Destination Describe(string folder)
        {
            string full = Path.GetFullPath(folder);
            var dest = new Destination { LastPath = full, VolumeId = "", VolumeLabel = "", RelativePath = "" };
            string root = Path.GetPathRoot(full);
            foreach (VolumeInfo v in List())
            {
                if (!string.Equals(v.Root, root, StringComparison.OrdinalIgnoreCase)) continue;
                dest.VolumeId = v.Id;
                dest.VolumeLabel = v.Label;
                dest.RelativePath = full.Substring(root.Length);
                break;
            }
            return dest;
        }

        // Devuelve la ruta actual del destino, o null si su disco no esta conectado.
        public static string Resolve(Destination dest)
        {
            if (dest == null) return null;
            if (string.IsNullOrEmpty(dest.VolumeId))
            {
                if (string.IsNullOrEmpty(dest.LastPath)) return null;
                return Directory.Exists(dest.LastPath) ? dest.LastPath : null;
            }
            string fallback = null;
            foreach (VolumeInfo v in List())
            {
                if (v.Id != dest.VolumeId) continue;
                string path = Path.Combine(v.Root, dest.RelativePath ?? "");
                if (Directory.Exists(path)) return path;
                if (fallback == null) fallback = path;
            }
            return fallback;
        }

        public static VolumeInfo Of(string path)
        {
            if (path == null) return null;
            string root = Path.GetPathRoot(path);
            foreach (VolumeInfo v in List())
                if (string.Equals(v.Root, root, StringComparison.OrdinalIgnoreCase)) return v;
            return null;
        }
    }
}
