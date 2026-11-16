using System;
using System.Collections.Generic;

namespace BuildSizeAnalyzer
{
    public enum BuildSizeTreeMode
    {
        Size = 0,
        Largest = 1,
        Duplicates = 2,
        Uncompressed = 3,
        UnusedResources = 4
    }

    public sealed class SizeNode
    {
        public string Id;
        public string Name;
        public string AssetPath;
        public bool IsFolder;
        public long DiskBytes;
        public long MemoryBytes = -1;
        public string Trailing;
        public string Detail;
        public string Reasons;
        public string IncludedBy;
        public bool Warning;
        public bool Visible;
        public long VisibleDisk;
        public long VisibleMemory;
        public int VisibleLeaves;
        public bool VisibleWarning;
        public readonly List<SizeNode> Children = new List<SizeNode>();
    }

    public static class BuildSizeTree
    {
        public static SizeNode Build(
            BuildSizeReport report,
            BuildSizeTreeMode mode,
            string search,
            long minBytes,
            bool warningsOnly,
            bool shippingDuplicatesOnly)
        {
            if (report == null)
                return new SizeNode { Id = "root", Name = "root", IsFolder = true };

            SizeNode root;
            switch (mode)
            {
                case BuildSizeTreeMode.Largest:
                    root = BuildLargest(report);
                    break;
                case BuildSizeTreeMode.Duplicates:
                    root = BuildDuplicates(report, shippingDuplicatesOnly);
                    break;
                case BuildSizeTreeMode.Uncompressed:
                    root = BuildIssues(report, IsImportKind, warningsOnly);
                    break;
                case BuildSizeTreeMode.UnusedResources:
                    root = BuildIssues(report, IsUnusedKind, warningsOnly);
                    break;
                default:
                    root = BuildSize(report);
                    break;
            }

            ApplyFilter(root, string.IsNullOrEmpty(search) ? string.Empty : search.Trim(), minBytes);
            return root;
        }

        private static SizeNode BuildSize(BuildSizeReport report)
        {
            var root = new SizeNode { Id = "root", Name = "Included", IsFolder = true };
            var folders = new Dictionary<string, SizeNode>(StringComparer.Ordinal);
            BuildSizeAsset[] assets = report.Assets ?? Array.Empty<BuildSizeAsset>();
            for (int i = 0; i < assets.Length; i++)
            {
                BuildSizeAsset asset = assets[i];
                if (asset == null || string.IsNullOrEmpty(asset.AssetPath))
                    continue;

                string[] parts = asset.AssetPath.Split('/');
                SizeNode parent = root;
                string partial = string.Empty;
                for (int part = 0; part < parts.Length; part++)
                {
                    partial = partial.Length == 0 ? parts[part] : partial + "/" + parts[part];
                    bool leaf = part == parts.Length - 1;
                    if (!leaf)
                    {
                        parent = GetFolder(folders, parent, partial, parts[part]);
                        continue;
                    }

                    parent.Children.Add(new SizeNode
                    {
                        Id = partial,
                        Name = parts[part],
                        AssetPath = asset.AssetPath,
                        IsFolder = false,
                        DiskBytes = asset.DiskBytes,
                        MemoryBytes = asset.EstimatedMemoryBytes,
                        Trailing = string.IsNullOrEmpty(asset.Issues) ? asset.Reasons : asset.Issues,
                        Detail = asset.Detail,
                        Reasons = asset.Reasons,
                        IncludedBy = asset.IncludedBy,
                        Warning = asset.HasWarning
                    });
                }
            }

            Sum(root);
            return root;
        }

        private static SizeNode GetFolder(Dictionary<string, SizeNode> folders, SizeNode parent, string id, string name)
        {
            if (folders.TryGetValue(id, out SizeNode existing))
                return existing;

            var folder = new SizeNode
            {
                Id = id,
                Name = name,
                AssetPath = id,
                IsFolder = true,
                MemoryBytes = 0
            };
            folders.Add(id, folder);
            parent.Children.Add(folder);
            return folder;
        }

        private static void Sum(SizeNode node)
        {
            if (!node.IsFolder)
                return;

            long disk = 0;
            long memory = 0;
            for (int i = 0; i < node.Children.Count; i++)
            {
                SizeNode child = node.Children[i];
                Sum(child);
                disk += child.DiskBytes;
                if (child.MemoryBytes > 0)
                {
                    memory += child.MemoryBytes;
                }
            }

            node.DiskBytes = disk;
            node.MemoryBytes = memory;
            node.Children.Sort(CompareByDisk);
        }

        private static SizeNode BuildLargest(BuildSizeReport report)
        {
            var root = new SizeNode { Id = "root", Name = "Largest", IsFolder = true };
            BuildSizeAsset[] assets = report.Assets ?? Array.Empty<BuildSizeAsset>();
            int count = Math.Min(assets.Length, 300);
            for (int i = 0; i < count; i++)
                root.Children.Add(LeafFromAsset(assets[i], "largest:" + assets[i].AssetPath));

            return root;
        }

        private static SizeNode BuildDuplicates(BuildSizeReport report, bool shippingDuplicatesOnly)
        {
            var root = new SizeNode { Id = "root", Name = "Duplicates", IsFolder = true };
            BuildSizeDuplicateGroup[] groups = report.DuplicateGroups ?? Array.Empty<BuildSizeDuplicateGroup>();
            for (int i = 0; i < groups.Length; i++)
            {
                BuildSizeDuplicateGroup group = groups[i];
                if (group == null || group.AssetPaths == null || group.AssetPaths.Length < 2)
                    continue;
                if (shippingDuplicatesOnly && group.IncludedCount < 2)
                    continue;

                string title = (group.FileNamesDiffer ? "Different filenames" : "Same filename")
                    + " · " + group.AssetPaths.Length.ToString()
                    + " files · " + BuildSizeText.FormatBytes(group.DiskBytesEach);
                var parent = new SizeNode
                {
                    Id = "dup:" + group.Hash,
                    Name = title,
                    IsFolder = true,
                    DiskBytes = group.DiskBytesEach,
                    MemoryBytes = -1,
                    Trailing = "Waste " + BuildSizeText.FormatBytes(group.WastedBytes)
                        + " · " + group.IncludedCount.ToString() + " in build",
                    Detail = "Each file is " + BuildSizeText.FormatBytes(group.DiskBytesEach)
                        + ". Waste counts extra copies that are included in the build.",
                    Warning = group.WastedBytes > 0
                };

                for (int pathIndex = 0; pathIndex < group.AssetPaths.Length; pathIndex++)
                {
                    string path = group.AssetPaths[pathIndex];
                    bool included = group.IncludedFlags != null
                        && pathIndex < group.IncludedFlags.Length
                        && group.IncludedFlags[pathIndex] != 0;
                    parent.Children.Add(new SizeNode
                    {
                        Id = parent.Id + ":" + path,
                        Name = path,
                        AssetPath = path,
                        DiskBytes = group.DiskBytesEach,
                        MemoryBytes = -1,
                        Trailing = included ? "In build" : "Not in build",
                        Detail = group.FileNamesDiffer
                            ? "Exact byte-for-byte copy saved under a different file name."
                            : "Exact byte-for-byte copy stored in another folder.",
                        Warning = included && group.WastedBytes > 0
                    });
                }

                root.Children.Add(parent);
            }

            return root;
        }

        private static SizeNode BuildIssues(BuildSizeReport report, Func<string, bool> includeKind, bool warningsOnly)
        {
            var root = new SizeNode { Id = "root", Name = "Issues", IsFolder = true };
            var assets = IndexAssets(report);
            BuildSizeIssue[] issues = report.Issues ?? Array.Empty<BuildSizeIssue>();
            for (int i = 0; i < issues.Length; i++)
            {
                BuildSizeIssue issue = issues[i];
                if (issue == null || !includeKind(issue.Kind))
                    continue;
                if (warningsOnly && !string.Equals(issue.Severity, "warning", StringComparison.Ordinal))
                    continue;

                assets.TryGetValue(issue.AssetPath ?? string.Empty, out BuildSizeAsset asset);
                string detail = asset != null && !string.IsNullOrEmpty(asset.Detail)
                    ? asset.Detail
                    : (issue.Message ?? string.Empty);
                if (!string.IsNullOrEmpty(issue.Message) && detail.IndexOf(issue.Message, StringComparison.Ordinal) < 0)
                {
                    detail = detail + "\n" + issue.Message;
                }
                if (!string.IsNullOrEmpty(issue.RelatedPaths))
                {
                    detail = detail + "\n" + issue.RelatedPaths;
                }

                root.Children.Add(new SizeNode
                {
                    Id = "issue:" + issue.Kind + ":" + issue.AssetPath,
                    Name = string.IsNullOrEmpty(issue.AssetPath) ? issue.Kind : issue.AssetPath,
                    AssetPath = issue.AssetPath,
                    DiskBytes = issue.DiskBytes,
                    MemoryBytes = issue.EstimatedMemoryBytes,
                    Trailing = IssueLabel(issue.Kind),
                    Detail = detail,
                    Reasons = asset != null ? asset.Reasons : string.Empty,
                    IncludedBy = asset != null ? asset.IncludedBy : string.Empty,
                    Warning = string.Equals(issue.Severity, "warning", StringComparison.Ordinal)
                });
            }

            root.Children.Sort(CompareByMemory);
            return root;
        }

        private static SizeNode LeafFromAsset(BuildSizeAsset asset, string id)
        {
            return new SizeNode
            {
                Id = id,
                Name = asset.AssetPath,
                AssetPath = asset.AssetPath,
                DiskBytes = asset.DiskBytes,
                MemoryBytes = asset.EstimatedMemoryBytes,
                Trailing = string.IsNullOrEmpty(asset.Issues) ? asset.AssetType : asset.Issues,
                Detail = asset.Detail,
                Reasons = asset.Reasons,
                IncludedBy = asset.IncludedBy,
                Warning = asset.HasWarning
            };
        }

        private static Dictionary<string, BuildSizeAsset> IndexAssets(BuildSizeReport report)
        {
            var map = new Dictionary<string, BuildSizeAsset>(StringComparer.Ordinal);
            BuildSizeAsset[] assets = report.Assets ?? Array.Empty<BuildSizeAsset>();
            for (int i = 0; i < assets.Length; i++)
            {
                BuildSizeAsset asset = assets[i];
                if (asset == null || string.IsNullOrEmpty(asset.AssetPath) || map.ContainsKey(asset.AssetPath))
                    continue;
                map.Add(asset.AssetPath, asset);
            }

            return map;
        }

        private static void ApplyFilter(SizeNode node, string search, long minBytes)
        {
            if (!node.IsFolder)
            {
                bool matchesSearch = Matches(node, search);
                bool matchesSize = minBytes <= 0
                    || node.DiskBytes >= minBytes
                    || node.MemoryBytes >= minBytes;
                node.Visible = matchesSearch && matchesSize;
                node.VisibleDisk = node.Visible ? node.DiskBytes : 0;
                node.VisibleMemory = node.Visible && node.MemoryBytes > 0 ? node.MemoryBytes : 0;
                node.VisibleLeaves = node.Visible ? 1 : 0;
                node.VisibleWarning = node.Visible && node.Warning;
                return;
            }

            long disk = 0;
            long memory = 0;
            int leaves = 0;
            bool warning = false;
            for (int i = 0; i < node.Children.Count; i++)
            {
                SizeNode child = node.Children[i];
                ApplyFilter(child, search, minBytes);
                disk += child.VisibleDisk;
                memory += child.VisibleMemory;
                leaves += child.VisibleLeaves;
                warning |= child.VisibleWarning;
            }

            node.Visible = leaves > 0;
            node.VisibleDisk = disk;
            node.VisibleMemory = memory;
            node.VisibleLeaves = leaves;
            node.VisibleWarning = warning;
        }

        private static bool Matches(SizeNode node, string search)
        {
            if (string.IsNullOrEmpty(search))
                return true;
            if (!string.IsNullOrEmpty(node.Name) && node.Name.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (!string.IsNullOrEmpty(node.AssetPath) && node.AssetPath.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (!string.IsNullOrEmpty(node.Detail) && node.Detail.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (!string.IsNullOrEmpty(node.Trailing) && node.Trailing.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            if (!string.IsNullOrEmpty(node.Reasons) && node.Reasons.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            return false;
        }

        private static bool IsImportKind(string kind)
        {
            return kind == "uncompressed-texture"
                || kind == "uncompressed-audio"
                || kind == "read-write-texture";
        }

        private static bool IsUnusedKind(string kind)
        {
            return kind == "unused-resources";
        }

        private static string IssueLabel(string kind)
        {
            switch (kind)
            {
                case "duplicate-texture":
                    return "Duplicate texture";
                case "uncompressed-texture":
                    return "Uncompressed texture";
                case "uncompressed-audio":
                    return "Uncompressed audio";
                case "read-write-texture":
                    return "Read/Write";
                case "unused-resources":
                    return "Unused Resources";
                default:
                    return kind ?? string.Empty;
            }
        }

        private static int CompareByDisk(SizeNode a, SizeNode b)
        {
            int disk = b.DiskBytes.CompareTo(a.DiskBytes);
            if (disk != 0)
                return disk;
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        }

        private static int CompareByMemory(SizeNode a, SizeNode b)
        {
            int memory = b.MemoryBytes.CompareTo(a.MemoryBytes);
            if (memory != 0)
                return memory;
            return b.DiskBytes.CompareTo(a.DiskBytes);
        }
    }
}
