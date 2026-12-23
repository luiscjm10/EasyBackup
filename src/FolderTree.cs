using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace RespaldoContable
{
    // Arbol de carpetas con casillas. Cada raiz es un origen; desmarcar agrega a su lista Excluded.
    class FolderTree
    {
        class Node
        {
            public SourceFolder Source;
            public string Rel;          // "" en la raiz
            public CheckBox Box;        // null en la raiz
        }

        readonly TreeView tree;
        bool updating;
        public readonly List<SourceFolder> Sources = new List<SourceFolder>();

        // Tamaño total de cada carpeta; se calcula en segundo plano.
        readonly Dictionary<string, long> sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        volatile bool closed;

        public FolderTree(TreeView tree) { this.tree = tree; }

        public void Close() { closed = true; }

        void Measure(string root)
        {
            System.Threading.ThreadPool.QueueUserWorkItem(state =>
            {
                var order = new List<string> { root };
                var own = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                var children = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < order.Count && !closed; i++)
                {
                    string dir = order[i];
                    long total = 0;
                    var subs = new List<string>();
                    try
                    {
                        foreach (FileSystemInfo entry in new DirectoryInfo(BackupEngine.L(dir)).GetFileSystemInfos())
                        {
                            if ((entry.Attributes & FileAttributes.Directory) == 0)
                            {
                                if (!BackupEngine.Skip(entry.Name)) total += ((FileInfo)entry).Length;
                            }
                            else if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
                                subs.Add(Path.Combine(dir, entry.Name));
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    own[dir] = total;
                    children[dir] = subs;
                    order.AddRange(subs);
                }
                if (closed) return;

                // De abajo hacia arriba: cada carpeta suma sus subcarpetas.
                for (int i = order.Count - 1; i >= 0; i--)
                    foreach (string sub in children[order[i]]) own[order[i]] += own[sub];

                tree.Dispatcher.BeginInvoke(new Action(() =>
                {
                    foreach (var pair in own) sizes[pair.Key] = pair.Value;
                    foreach (TreeViewItem item in tree.Items) Update(item);
                }));
            });
        }

        static string Key(SourceFolder source, string rel)
        {
            return rel.Length == 0 ? source.Path : Path.Combine(source.Path, rel);
        }

        public void Add(SourceFolder source)
        {
            if (source.Excluded == null) source.Excluded = new List<string>();
            Sources.Add(source);
            var item = new TreeViewItem
            {
                Header = new TextBlock { Text = source.Path + "\nCalculando tamaño…", FontWeight = FontWeights.SemiBold },
                Tag = new Node { Source = source, Rel = "" }
            };
            Lazy(item);
            tree.Items.Add(item);
            item.IsExpanded = true;
            Measure(source.Path);
        }

        // Quita el origen al que pertenece el elemento seleccionado.
        public void RemoveSelected()
        {
            var selected = tree.SelectedItem as TreeViewItem;
            if (selected == null) return;
            SourceFolder source = ((Node)selected.Tag).Source;
            Sources.Remove(source);
            tree.Items.Remove(tree.Items.Cast<TreeViewItem>().First(i => ((Node)i.Tag).Source == source));
        }

        // Las subcarpetas se leen solo al desplegar.
        void Lazy(TreeViewItem item)
        {
            item.Items.Add(null);
            item.Expanded += (s, e) =>
            {
                e.Handled = true;
                if (item.Items.Count != 1 || item.Items[0] != null) return;
                item.Items.Clear();
                var node = (Node)item.Tag;
                foreach (DirectoryInfo dir in Subfolders(Path.Combine(node.Source.Path, node.Rel)))
                    item.Items.Add(Child(node.Source, Path.Combine(node.Rel, dir.Name), dir));
                Update(item);
            };
        }

        static List<DirectoryInfo> Subfolders(string path)
        {
            try
            {
                return new DirectoryInfo(BackupEngine.L(path)).GetDirectories()
                    .Where(d => (d.Attributes & FileAttributes.ReparsePoint) == 0
                        && (d.Attributes & FileAttributes.System) == 0)
                    .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return new List<DirectoryInfo>();
        }

        TreeViewItem Child(SourceFolder source, string rel, DirectoryInfo dir)
        {
            var box = new CheckBox { Content = dir.Name.Replace("_", "__") };
            var item = new TreeViewItem { Header = box, Tag = new Node { Source = source, Rel = rel, Box = box } };
            if (Subfolders(Path.Combine(source.Path, rel)).Count > 0) Lazy(item);
            // Checked/Unchecked y no Click: tambien responde a lectores de pantalla y teclado.
            RoutedEventHandler changed = (s, e) =>
            {
                if (updating) return;
                Toggle(source, rel);
                foreach (TreeViewItem root in tree.Items) Update(root);
            };
            box.Checked += changed;
            box.Unchecked += changed;
            return item;
        }

        static bool Under(string rel, string parent)
        {
            return rel.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
        }

        static void Toggle(SourceFolder source, string rel)
        {
            List<string> list = source.Excluded;
            bool wasExcluded = list.Contains(rel, StringComparer.OrdinalIgnoreCase);
            bool wasPartial = list.Any(x => Under(x, rel));
            list.RemoveAll(x => x.Equals(rel, StringComparison.OrdinalIgnoreCase) || Under(x, rel));
            if (!wasExcluded && !wasPartial) list.Add(rel);
        }

        // Marca: se copia entera; guion: se omite algo de dentro; vacia: no se copia.
        void Update(TreeViewItem item)
        {
            var node = (Node)item.Tag;
            long size;
            bool known = sizes.TryGetValue(Key(node.Source, node.Rel), out size);
            if (node.Box == null && known)
            {
                long omitted = 0, one;
                foreach (string rel in node.Source.Excluded)
                    if (sizes.TryGetValue(Key(node.Source, rel), out one)) omitted += one;
                ((TextBlock)item.Header).Text = node.Source.Path + "\nSe copiará " + Text.Size(Math.Max(0, size - omitted))
                    + " de " + Text.Size(size);
            }
            if (node.Box != null)
            {
                string name = Path.GetFileName(node.Rel).Replace("_", "__");
                node.Box.Content = known ? name + "    (" + Text.Size(size) + ")" : name;
                List<string> list = node.Source.Excluded;
                bool parentOff = list.Any(x => Under(node.Rel, x));
                bool off = parentOff || list.Contains(node.Rel, StringComparer.OrdinalIgnoreCase);
                updating = true;
                node.Box.IsChecked = off ? false : list.Any(x => Under(x, node.Rel)) ? (bool?)null : true;
                node.Box.IsEnabled = !parentOff;
                updating = false;
            }
            foreach (object child in item.Items)
                if (child != null) Update((TreeViewItem)child);
        }
    }
}
