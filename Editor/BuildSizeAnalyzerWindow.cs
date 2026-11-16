using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace BuildSizeAnalyzer
{
    /// <summary>
    /// Tools &gt; Build Size Analyzer. Reads scenes, Resources, StreamingAssets, and Addressables,
    /// then points at the assets that account for the size.
    /// </summary>
    public sealed class BuildSizeAnalyzerWindow : EditorWindow
    {
        private const string IncludeScenesPref = "BuildSizeAnalyzer.IncludeScenesNotInBuild";
        private const float RowHeight = 20f;
        private const float DiskColumn = 88f;
        private const float MemoryColumn = 88f;
        private const float NotesColumn = 210f;

        private static readonly string[] Tabs =
        {
            "Size",
            "Largest",
            "Duplicates",
            "Uncompressed",
            "Unused Resources"
        };

        private static readonly string[] SizeFilters = { "All sizes", "Over 1 MB", "Over 10 MB" };
        private static readonly Color SelectedColor = new Color(0.24f, 0.48f, 0.9f, 0.35f);
        private static readonly Color WarningColor = new Color(0.85f, 0.55f, 0.1f, 0.18f);
        private static readonly Color StripeColor = new Color(0f, 0f, 0f, 0.06f);

        private static GUIStyle s_rowLabel;

        private BuildSizeReport _report;
        private readonly List<FlatRow> _rows = new List<FlatRow>();
        private readonly HashSet<string> _expanded = new HashSet<string>(StringComparer.Ordinal);
        private Vector2 _scroll;
        private string _search = string.Empty;
        private string _status = "Scan reads the project and does not change import settings.";
        private BuildSizeTreeMode _tab;
        private int _sizeFilter;
        private bool _includeScenesNotInBuild;
        private bool _warningsOnly = true;
        private bool _onlyShippingDuplicates = true;
        private bool _showNotes;
        private bool _rowsDirty = true;
        private string _selectedId;
        private FlatRow _selected;

        [MenuItem("Tools/Build Size Analyzer", false, 50)]
        public static void Open()
        {
            var window = GetWindow<BuildSizeAnalyzerWindow>("Build Size Analyzer");
            window.minSize = new Vector2(860f, 520f);
            window.Show();
        }

        private void OnEnable()
        {
            titleContent = new GUIContent("Build Size Analyzer");
            minSize = new Vector2(860f, 520f);
            _includeScenesNotInBuild = EditorPrefs.GetBool(IncludeScenesPref, false);
            _rowsDirty = true;
        }

        private void OnDisable()
        {
            EditorPrefs.SetBool(IncludeScenesPref, _includeScenesNotInBuild);
        }

        private void OnGUI()
        {
            if (Event.current.type == EventType.Layout && _rowsDirty)
            {
                RebuildRows();
                _rowsDirty = false;
            }

            DrawToolbar();
            DrawSummary();
            DrawFilters();
            DrawHeader();
            DrawRows();
            DrawSelection();

            if (_rowsDirty)
            {
                Repaint();
            }
        }

        private void DrawToolbar()
        {
            EditorGUILayout.Space(4f);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Scan Project", GUILayout.Height(24f), GUILayout.Width(140f)))
            {
                Scan();
            }

            using (new EditorGUI.DisabledScope(_report == null))
            {
                if (GUILayout.Button("Export Report", GUILayout.Height(24f), GUILayout.Width(120f)))
                {
                    Export();
                }
            }

            GUILayout.FlexibleSpace();
            string target = _report != null
                ? _report.ActiveBuildTarget
                : EditorUserBuildSettings.activeBuildTarget.ToString();
            GUILayout.Label("Target " + target, EditorStyles.miniLabel);
            EditorGUILayout.EndHorizontal();

            EditorGUI.BeginChangeCheck();
            _includeScenesNotInBuild = EditorGUILayout.ToggleLeft(
                "Include scenes that are not in the build",
                _includeScenesNotInBuild);
            if (EditorGUI.EndChangeCheck())
            {
                EditorPrefs.SetBool(IncludeScenesPref, _includeScenesNotInBuild);
            }

            if (_report == null)
            {
                EditorGUILayout.HelpBox(
                    "Scans enabled Build Settings scenes and their dependencies, every Resources folder, StreamingAssets, and Addressable groups when that package is installed. "
                    + "Click a file to highlight it in the Project window. The first scan walks project references and can take a minute. "
                    + "Disk is the source file size. Memory is an estimate for textures and audio on the active build target.",
                    MessageType.Info);
            }

            if (!string.IsNullOrEmpty(_status))
            {
                EditorGUILayout.LabelField(_status, EditorStyles.wordWrappedMiniLabel);
            }
        }

        private void DrawSummary()
        {
            if (_report == null)
                return;

            BuildSizeSummary summary = _report.Summary;
            EditorGUILayout.LabelField(
                Count(summary.IncludedAssetCount) + " included assets    "
                + BuildSizeText.FormatBytes(summary.TotalDiskBytes) + " disk    "
                + BuildSizeText.FormatBytes(summary.TotalEstimatedMemoryBytes) + " texture/audio memory    "
                + summary.ScanSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s",
                EditorStyles.boldLabel);

            EditorGUILayout.LabelField(
                "Resources folder " + BuildSizeText.FormatBytes(summary.ResourcesDiskBytes)
                + " (" + Count(summary.ResourcesAssetCount) + ")    "
                + "Only pulled by Resources " + BuildSizeText.FormatBytes(summary.OnlyResourcesDependencyDiskBytes) + "    "
                + "StreamingAssets " + BuildSizeText.FormatBytes(summary.StreamingAssetsDiskBytes),
                EditorStyles.miniLabel);

            int otherDuplicates = summary.DuplicateGroupCount - summary.ShippingDuplicateGroupCount;
            string duplicateText = "Duplicate waste " + BuildSizeText.FormatBytes(summary.DuplicateWastedBytes)
                + " (" + Count(summary.ShippingDuplicateGroupCount) + " shipping groups)";
            if (otherDuplicates > 0)
            {
                duplicateText += ", " + Count(otherDuplicates) + " more not shipping";
            }

            EditorGUILayout.LabelField(
                duplicateText + "    "
                + "Uncompressed textures " + Count(summary.UncompressedTextureCount) + "    "
                + "Uncompressed audio " + Count(summary.UncompressedAudioCount) + "    "
                + "Read/Write " + Count(summary.ReadWriteTextureCount) + "    "
                + "Unused Resources " + Count(summary.UnusedResourcesCount)
                + " (" + BuildSizeText.FormatBytes(summary.UnusedResourcesDiskBytes) + ")",
                EditorStyles.miniLabel);

            if (!string.IsNullOrEmpty(_report.AddressablesStatus))
            {
                EditorGUILayout.HelpBox(_report.AddressablesStatus, MessageType.Info);
            }

            if (summary.BuildSceneCount == 0 && !_report.IncludedScenesNotInBuild)
            {
                EditorGUILayout.HelpBox(
                    "No enabled scenes in Build Settings. Turn on \"Include scenes that are not in the build\" or enable scenes, then scan again.",
                    MessageType.Warning);
            }

            bool staleTarget = _report.ActiveBuildTarget != EditorUserBuildSettings.activeBuildTarget.ToString();
            bool staleScenes = _report.IncludedScenesNotInBuild != _includeScenesNotInBuild;
            if (staleTarget || staleScenes)
            {
                EditorGUILayout.HelpBox(
                    "The active build target or the scene option changed. Scan again to refresh this report.",
                    MessageType.Warning);
            }

            _showNotes = EditorGUILayout.Foldout(_showNotes, "About this report");
            if (!_showNotes)
                return;

            string[] notes = _report.Notes ?? Array.Empty<string>();
            for (int i = 0; i < notes.Length; i++)
                EditorGUILayout.LabelField(notes[i], EditorStyles.wordWrappedMiniLabel);

            EditorGUILayout.SelectableLabel(BuildSizeAnalyzerCli.CommandLine, EditorStyles.textField, GUILayout.Height(36f));
        }

        private void DrawFilters()
        {
            if (_report == null)
                return;

            int tab = GUILayout.Toolbar((int)_tab, Tabs);
            if (tab != (int)_tab)
            {
                _tab = (BuildSizeTreeMode)tab;
                _scroll = Vector2.zero;
                _rowsDirty = true;
            }

            EditorGUILayout.BeginHorizontal();
            EditorGUI.BeginChangeCheck();
            _search = EditorGUILayout.TextField("Search", _search);
            if (EditorGUI.EndChangeCheck())
            {
                _rowsDirty = true;
            }

            if (_tab == BuildSizeTreeMode.Size || _tab == BuildSizeTreeMode.Largest)
            {
                int nextFilter = EditorGUILayout.Popup(_sizeFilter, SizeFilters, GUILayout.Width(110f));
                if (nextFilter != _sizeFilter)
                {
                    _sizeFilter = nextFilter;
                    _rowsDirty = true;
                }
            }
            else if (_tab == BuildSizeTreeMode.Duplicates)
            {
                EditorGUI.BeginChangeCheck();
                _onlyShippingDuplicates = EditorGUILayout.ToggleLeft(
                    "Only extra copies that ship",
                    _onlyShippingDuplicates,
                    GUILayout.Width(190f));
                if (EditorGUI.EndChangeCheck())
                {
                    _rowsDirty = true;
                }
            }
            else
            {
                EditorGUI.BeginChangeCheck();
                _warningsOnly = EditorGUILayout.ToggleLeft("Warnings only", _warningsOnly, GUILayout.Width(120f));
                if (EditorGUI.EndChangeCheck())
                {
                    _rowsDirty = true;
                }
            }

            EditorGUILayout.EndHorizontal();
        }

        private void DrawHeader()
        {
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("Asset", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            GUILayout.Label(new GUIContent("Disk", "Source file size."), EditorStyles.boldLabel, GUILayout.Width(DiskColumn));
            GUILayout.Label(new GUIContent("Memory", "Estimated texture and audio memory."), EditorStyles.boldLabel, GUILayout.Width(MemoryColumn));
            GUILayout.Label("Notes", EditorStyles.boldLabel, GUILayout.Width(NotesColumn));
            GUILayout.Space(16f);
            EditorGUILayout.EndHorizontal();
        }

        private void DrawRows()
        {
            int count = _rows.Count;
            int first = count == 0 ? 0 : Mathf.Clamp(Mathf.FloorToInt(_scroll.y / RowHeight) - 1, 0, count - 1);
            int visible = Mathf.Max(8, Mathf.CeilToInt(position.height / RowHeight) + 8);
            int last = Mathf.Min(count, first + visible);

            _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true));
            if (count == 0)
            {
                string empty = "Nothing matches the current filters.";
                if (_report == null)
                {
                    empty = "Run a scan to fill this list.";
                }
                else if (_rowsDirty)
                {
                    empty = "Building the list.";
                }

                EditorGUILayout.LabelField(empty);
                EditorGUILayout.EndScrollView();
                return;
            }

            if (first > 0)
            {
                GUILayout.Space(first * RowHeight);
            }

            for (int i = first; i < last; i++)
                DrawRow(_rows[i], i);

            int remaining = count - last;
            if (remaining > 0)
            {
                GUILayout.Space(remaining * RowHeight);
            }

            EditorGUILayout.EndScrollView();
        }

        private void DrawRow(FlatRow row, int index)
        {
            Rect rect = EditorGUILayout.BeginHorizontal(GUILayout.Height(RowHeight));
            if (Event.current.type == EventType.Repaint)
            {
                if (row.Id == _selectedId)
                {
                    EditorGUI.DrawRect(rect, SelectedColor);
                }
                else if (row.Warning)
                {
                    EditorGUI.DrawRect(rect, WarningColor);
                }
                else if ((index & 1) == 0)
                {
                    EditorGUI.DrawRect(rect, StripeColor);
                }
            }

            GUILayout.Space(4f + row.Depth * 14f);
            if (row.HasChildren)
            {
                Rect foldRect = GUILayoutUtility.GetRect(14f, RowHeight, GUILayout.Width(14f));
                bool open = EditorGUI.Foldout(foldRect, row.Expanded, GUIContent.none, true);
                if (open != row.Expanded)
                {
                    SetExpanded(row.Id, open);
                }
            }
            else
            {
                GUILayout.Space(14f);
            }

            Texture icon = null;
            if (!string.IsNullOrEmpty(row.AssetPath))
            {
                icon = AssetDatabase.GetCachedIcon(row.AssetPath);
            }
            if (icon == null && row.IsFolder)
            {
                GUIContent folder = EditorGUIUtility.IconContent("Folder Icon");
                icon = folder != null ? folder.image : null;
            }

            if (icon != null)
            {
                GUILayout.Label(icon, GUILayout.Width(16f), GUILayout.Height(16f));
            }
            else
            {
                GUILayout.Space(16f);
            }

            if (GUILayout.Button(row.Label, RowLabel(), GUILayout.Height(RowHeight)))
            {
                _selectedId = row.Id;
                _selected = row;
                if (row.IsFolder)
                {
                    SetExpanded(row.Id, !row.Expanded);
                }
                else if (!string.IsNullOrEmpty(row.AssetPath))
                {
                    PingAsset(row.AssetPath);
                }

                if (!row.IsFolder && Event.current.clickCount == 2 && !string.IsNullOrEmpty(row.AssetPath))
                {
                    UnityEngine.Object asset = AssetDatabase.LoadMainAssetAtPath(row.AssetPath);
                    if (asset != null)
                    {
                        AssetDatabase.OpenAsset(asset);
                    }
                }
            }

            GUILayout.Label(BuildSizeText.FormatBytes(row.DiskBytes), GUILayout.Width(DiskColumn));
            GUILayout.Label(BuildSizeText.FormatBytes(row.MemoryBytes), GUILayout.Width(MemoryColumn));
            GUILayout.Label(Trim(row.Trailing, 34), GUILayout.Width(NotesColumn));
            EditorGUILayout.EndHorizontal();
        }

        private void DrawSelection()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            if (string.IsNullOrEmpty(_selected.AssetPath) && string.IsNullOrEmpty(_selected.Label))
            {
                EditorGUILayout.LabelField("Select a row. Files are highlighted in the Project window.");
                EditorGUILayout.EndVertical();
                return;
            }

            EditorGUILayout.BeginHorizontal();
            string path = string.IsNullOrEmpty(_selected.AssetPath) ? _selected.Label : _selected.AssetPath;
            EditorGUILayout.SelectableLabel(path, EditorStyles.textField, GUILayout.Height(18f));
            using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(_selected.AssetPath)))
            {
                if (GUILayout.Button("Ping", GUILayout.Width(64f)))
                {
                    PingAsset(_selected.AssetPath);
                }
                if (GUILayout.Button("Reveal", GUILayout.Width(64f)))
                {
                    EditorUtility.RevealInFinder(_selected.AssetPath);
                }
                if (GUILayout.Button("Copy Path", GUILayout.Width(80f)))
                {
                    EditorGUIUtility.systemCopyBuffer = _selected.AssetPath;
                }
            }

            EditorGUILayout.EndHorizontal();
            EditorGUILayout.LabelField(
                BuildSizeText.FormatBytes(_selected.DiskBytes) + " disk    "
                + BuildSizeText.FormatBytes(_selected.MemoryBytes) + " memory",
                EditorStyles.miniLabel);

            if (!string.IsNullOrEmpty(_selected.Reasons))
            {
                EditorGUILayout.LabelField("Why: " + _selected.Reasons, EditorStyles.wordWrappedMiniLabel);
            }
            if (!string.IsNullOrEmpty(_selected.IncludedBy))
            {
                EditorGUILayout.LabelField("Included by: " + _selected.IncludedBy, EditorStyles.wordWrappedMiniLabel);
            }
            if (!string.IsNullOrEmpty(_selected.Trailing) && _selected.Trailing != _selected.Reasons)
            {
                EditorGUILayout.LabelField(_selected.Trailing, EditorStyles.wordWrappedMiniLabel);
            }
            if (!string.IsNullOrEmpty(_selected.Detail))
            {
                EditorGUILayout.LabelField(_selected.Detail, EditorStyles.wordWrappedMiniLabel);
            }

            EditorGUILayout.EndVertical();
        }

        private void Scan()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                _status = "Wait until the editor finishes compiling and importing, then scan.";
                return;
            }

            try
            {
                var options = new BuildSizeScanOptions
                {
                    IncludeScenesNotInBuild = _includeScenesNotInBuild
                };

                BuildSizeReport report = BuildSizeScanner.Scan(options, (progress, message) =>
                {
                    return EditorUtility.DisplayCancelableProgressBar("Build Size Analyzer", message, progress);
                });

                if (report == null)
                {
                    _status = "Scan cancelled.";
                    return;
                }

                _report = report;
                _expanded.Clear();
                _expanded.Add("Assets");
                _scroll = Vector2.zero;
                _selectedId = null;
                _selected = default;
                _rowsDirty = true;
                BuildSizeSummary summary = report.Summary;
                _status = "Included " + Count(summary.IncludedAssetCount) + " assets, "
                    + BuildSizeText.FormatBytes(summary.TotalDiskBytes) + " on disk.";
            }
            catch (Exception exception)
            {
                _status = "Scan failed: " + exception.Message;
                Debug.LogException(exception);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        private void Export()
        {
            if (_report == null)
                return;

            string root = Directory.GetParent(Application.dataPath).FullName;
            string folder = EditorUtility.OpenFolderPanel("Export Build Size Report", root, string.Empty);
            if (string.IsNullOrEmpty(folder))
                return;

            string assetsRoot = Path.GetFullPath(Application.dataPath);
            string chosen = Path.GetFullPath(folder);
            string assetsPrefix = assetsRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (chosen.Equals(assetsRoot, StringComparison.OrdinalIgnoreCase)
                || chosen.StartsWith(assetsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                bool exportHere = EditorUtility.DisplayDialog(
                    "Export outside Assets?",
                    "This folder is inside Assets, so Unity will import the report. Export here anyway?",
                    "Export Here",
                    "Cancel");
                if (!exportHere)
                    return;
            }

            try
            {
                string[] written = BuildSizeExporter.WriteReport(_report, folder);
                _status = "Wrote " + written.Length.ToString(CultureInfo.InvariantCulture) + " files to " + folder;
                EditorUtility.RevealInFinder(written[0]);
            }
            catch (Exception exception)
            {
                _status = "Export failed: " + exception.Message;
                Debug.LogException(exception);
            }
        }

        private void RebuildRows()
        {
            _rows.Clear();
            if (_report == null)
                return;

            bool reveal = _tab == BuildSizeTreeMode.Size
                && (!string.IsNullOrWhiteSpace(_search) || MinBytes() > 0);
            SizeNode root = BuildSizeTree.Build(
                _report,
                _tab,
                _search,
                MinBytes(),
                _warningsOnly,
                _onlyShippingDuplicates);
            Flatten(root, -1, reveal);
        }

        private void Flatten(SizeNode node, int depth, bool reveal)
        {
            if (node == null || !node.Visible)
                return;

            if (depth >= 0)
            {
                bool hasChildren = false;
                for (int i = 0; i < node.Children.Count; i++)
                {
                    if (node.Children[i].Visible)
                    {
                        hasChildren = true;
                        break;
                    }
                }

                bool expanded = hasChildren && (reveal || _expanded.Contains(node.Id));
                _rows.Add(MakeRow(node, depth, hasChildren, expanded));
                if (hasChildren && !expanded)
                    return;
            }

            for (int i = 0; i < node.Children.Count; i++)
                Flatten(node.Children[i], depth + 1, reveal);
        }

        private static FlatRow MakeRow(SizeNode node, int depth, bool hasChildren, bool expanded)
        {
            string label = node.IsFolder
                ? node.Name + " (" + node.VisibleLeaves.ToString(CultureInfo.InvariantCulture) + ")"
                : node.Name;
            string detail = node.Detail;
            if (node.IsFolder && string.IsNullOrEmpty(detail))
            {
                detail = "Sum of included files under this folder. Memory adds up textures and audio only.";
            }

            long memory = node.IsFolder ? node.VisibleMemory : node.MemoryBytes;
            if (node.IsFolder && memory <= 0 && node.MemoryBytes < 0)
            {
                memory = -1;
            }

            return new FlatRow
            {
                Id = node.Id,
                Label = label,
                AssetPath = node.AssetPath,
                Depth = depth,
                IsFolder = node.IsFolder,
                Expanded = expanded,
                HasChildren = hasChildren,
                DiskBytes = node.IsFolder ? node.VisibleDisk : node.DiskBytes,
                MemoryBytes = memory,
                Trailing = node.Trailing,
                Detail = detail,
                Reasons = node.Reasons,
                IncludedBy = node.IncludedBy,
                Warning = node.VisibleWarning
            };
        }

        private long MinBytes()
        {
            if (_tab != BuildSizeTreeMode.Size && _tab != BuildSizeTreeMode.Largest)
                return 0L;

            switch (_sizeFilter)
            {
                case 1:
                    return 1024L * 1024L;
                case 2:
                    return 10L * 1024L * 1024L;
                default:
                    return 0L;
            }
        }

        private void SetExpanded(string id, bool expanded)
        {
            if (string.IsNullOrEmpty(id))
                return;

            if (expanded)
            {
                _expanded.Add(id);
            }
            else
            {
                _expanded.Remove(id);
            }

            _rowsDirty = true;
        }

        private static void PingAsset(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
                return;

            UnityEngine.Object asset = AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (asset == null)
                return;

            Selection.activeObject = asset;
            EditorGUIUtility.PingObject(asset);
        }

        private static GUIStyle RowLabel()
        {
            if (s_rowLabel == null)
            {
                s_rowLabel = new GUIStyle(EditorStyles.label)
                {
                    alignment = TextAnchor.MiddleLeft,
                    clipping = TextClipping.Clip
                };
            }

            return s_rowLabel;
        }

        private static string Trim(string value, int max)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= max)
                return value ?? string.Empty;

            return value.Substring(0, max - 1) + "…";
        }

        private static string Count(int value)
        {
            return value.ToString("N0", CultureInfo.InvariantCulture);
        }

        private struct FlatRow
        {
            public string Id;
            public string Label;
            public string AssetPath;
            public int Depth;
            public bool IsFolder;
            public bool Expanded;
            public bool HasChildren;
            public long DiskBytes;
            public long MemoryBytes;
            public string Trailing;
            public string Detail;
            public string Reasons;
            public string IncludedBy;
            public bool Warning;
        }
    }
}
