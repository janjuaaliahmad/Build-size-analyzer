using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace BuildSizeAnalyzer
{
    public static class BuildSizeScanner
    {
        public const long TextureWarningBytes = 256L * 1024L;
        public const long AudioWarningBytes = 256L * 1024L;

        private const int IncludedByLimit = 8;
        private const int NoteLimit = 40;

        private static readonly HashSet<string> s_containerExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".unity", ".prefab", ".mat", ".asset", ".controller", ".overridecontroller", ".anim",
            ".playable", ".mask", ".guiskin", ".fontsettings", ".mixer", ".rendertexture",
            ".spriteatlas", ".preset", ".physicmaterial", ".physicsmaterial2d", ".flare",
            ".signal", ".inputactions", ".shader", ".shadergraph", ".shadersubgraph",
            ".terrainlayer", ".brush", ".lighting", ".cubemap", ".fbx", ".obj", ".dae", ".blend", ".vfx"
        };

        private static readonly HashSet<string> s_imageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".tga", ".tif", ".tiff", ".psd", ".bmp", ".exr", ".gif", ".hdr", ".webp"
        };

        private static bool s_scanning;

        public static BuildSizeReport Scan(BuildSizeScanOptions options, Func<float, string, bool> progress)
        {
            if (s_scanning)
                throw new InvalidOperationException("A build size scan is already running.");

            s_scanning = true;
            try
            {
                return ScanInternal(options ?? new BuildSizeScanOptions(), progress);
            }
            finally
            {
                s_scanning = false;
                EditorUtility.ClearProgressBar();
            }
        }

        private static BuildSizeReport ScanInternal(BuildSizeScanOptions options, Func<float, string, bool> progress)
        {
            var watch = Stopwatch.StartNew();
            var context = new ScanContext
            {
                Options = options,
                Progress = progress,
                BuildTarget = EditorUserBuildSettings.activeBuildTarget
            };
            context.TexturePlatform = TexturePlatformName(context.BuildTarget);
            context.AudioPlatform = AudioPlatformName(context.BuildTarget);
            context.AllPaths = AssetDatabase.GetAllAssetPaths();

            if (Tick(context, 0.02f, "Collecting scenes, Resources, and StreamingAssets"))
                return null;

            CollectSeeds(context);
            if (context.Cancelled)
                return null;

            if (Tick(context, 0.08f, "Reading asset references"))
                return null;

            if (!BuildDependencyCache(context))
                return null;

            if (!ExpandBuildRoots(context))
                return null;

            try
            {
                CollectAddressables(context);
            }
            catch (Exception exception)
            {
                context.AddressablesStatus = "Addressables scan failed: " + exception.Message;
            }

            if (context.Cancelled)
                return null;

            if (Tick(context, 0.62f, "Measuring included assets"))
                return null;

            var assets = new List<BuildSizeAsset>();
            var assetsByPath = new Dictionary<string, BuildSizeAsset>(StringComparer.Ordinal);
            if (!MeasureIncluded(context, assets, assetsByPath))
                return null;

            if (Tick(context, 0.78f, "Hashing possible duplicate textures"))
                return null;

            if (!FindDuplicates(context, assetsByPath))
                return null;

            if (Tick(context, 0.92f, "Flagging unused Resources"))
                return null;

            FlagUnusedResources(context, assetsByPath);
            if (context.Cancelled)
                return null;

            assets.Sort(CompareAssets);
            context.Issues.Sort(CompareIssues);
            context.DuplicateGroups.Sort(CompareGroups);
            context.BuildScenes.Sort(StringComparer.Ordinal);

            watch.Stop();
            return CreateReport(context, assets, watch.Elapsed.TotalSeconds);
        }

        private static void CollectSeeds(ScanContext context)
        {
            string[] paths = context.AllPaths;
            for (int i = 0; i < paths.Length; i++)
            {
                string path = paths[i];
                if (IsResourcesAsset(path) && ShouldReport(path))
                {
                    context.ResourcesAssets.Add(path);
                }

                if (IsStreamingAsset(path) && ShouldReport(path))
                {
                    context.StreamingAssets.Add(path);
                }

                if (!context.Options.IncludeScenesNotInBuild)
                    continue;
                if (!path.StartsWith("Assets/", StringComparison.Ordinal))
                    continue;
                if (IsEditorOnlyPath(path))
                    continue;
                if (string.Equals(Path.GetExtension(path), ".unity", StringComparison.OrdinalIgnoreCase))
                {
                    context.BuildScenes.Add(path);
                }
            }

            if (context.Options.IncludeScenesNotInBuild)
                return;

            EditorBuildSettingsScene[] scenes = EditorBuildSettings.scenes;
            for (int i = 0; i < scenes.Length; i++)
            {
                EditorBuildSettingsScene scene = scenes[i];
                if (scene == null || !scene.enabled || string.IsNullOrEmpty(scene.path))
                    continue;
                if (IsEditorOnlyPath(scene.path))
                {
                    AddNote(context, "Skipped Editor-folder build scene: " + scene.path);
                    continue;
                }

                if (string.IsNullOrEmpty(AbsolutePath(scene.path)))
                {
                    AddNote(context, "Build scene is missing on disk: " + scene.path);
                    continue;
                }

                context.BuildScenes.Add(scene.path);
            }
        }

        private static bool BuildDependencyCache(ScanContext context)
        {
            var containers = new List<string>();
            string[] paths = context.AllPaths;
            for (int i = 0; i < paths.Length; i++)
            {
                string path = paths[i];
                if (!path.StartsWith("Assets/", StringComparison.Ordinal))
                    continue;
                if (IsEditorOnlyPath(path) || IsGizmosPath(path))
                    continue;
                if (!IsContainer(path))
                    continue;
                containers.Add(path);
            }

            for (int i = 0; i < containers.Count; i++)
            {
                if ((i % 20) == 0)
                {
                    float t = 0.08f + 0.46f * (i / (float)Math.Max(1, containers.Count));
                    if (Tick(context, t, "References " + containers[i]))
                        return false;
                }

                GetDirectDependencies(context, containers[i]);
            }

            return !context.Cancelled;
        }

        private static bool ExpandBuildRoots(ScanContext context)
        {
            context.BuildScenes.Sort(StringComparer.Ordinal);
            var resources = new List<string>(context.ResourcesAssets);
            resources.Sort(StringComparer.Ordinal);
            var streaming = new List<string>(context.StreamingAssets);
            streaming.Sort(StringComparer.Ordinal);

            for (int i = 0; i < context.BuildScenes.Count; i++)
            {
                if ((i % 5) == 0 && Tick(context, 0.55f, "Scene dependencies " + context.BuildScenes[i]))
                    return false;

                string scene = context.BuildScenes[i];
                AddIncluded(context, scene, InclusionReason.BuildScene, null);
                WalkDependencies(context, scene, InclusionReason.SceneDependency);
                if (context.Cancelled)
                    return false;
            }

            for (int i = 0; i < resources.Count; i++)
            {
                if ((i % 25) == 0 && Tick(context, 0.57f, "Resources dependencies " + resources[i]))
                    return false;

                AddIncluded(context, resources[i], InclusionReason.Resources, null);
                if (IsContainer(resources[i]))
                {
                    WalkDependencies(context, resources[i], InclusionReason.ResourcesDependency);
                }
                if (context.Cancelled)
                    return false;
            }

            for (int i = 0; i < streaming.Count; i++)
                AddIncluded(context, streaming[i], InclusionReason.StreamingAssets, null);

            return !context.Cancelled;
        }

        private static void CollectAddressables(ScanContext context)
        {
            Type settingsType = FindType("UnityEditor.AddressableAssets.AddressableAssetSettingsDefaultObject");
            if (settingsType == null)
            {
                context.AddressablesStatus = "Addressables package is not installed. Groups were not scanned.";
                return;
            }

            PropertyInfo settingsProperty = settingsType.GetProperty("Settings", BindingFlags.Public | BindingFlags.Static);
            object settings = settingsProperty == null ? null : settingsProperty.GetValue(null, null);
            if (settings == null)
            {
                context.AddressablesStatus = "Addressables is installed, but no Addressable Asset Settings were found.";
                return;
            }

            IEnumerable groups = ReadEnumerable(settings, "groups");
            if (groups == null)
            {
                context.AddressablesStatus = "Addressables settings have no groups.";
                return;
            }

            int entries = 0;
            foreach (object group in groups)
            {
                if (group == null)
                    continue;

                IEnumerable groupEntries = ReadEnumerable(group, "entries");
                if (groupEntries == null)
                    continue;

                foreach (object entry in groupEntries)
                {
                    if (entry == null)
                        continue;

                    string assetPath = ReadString(entry, "AssetPath");
                    if (string.IsNullOrEmpty(assetPath))
                        continue;

                    string address = ReadString(entry, "address");
                    if (string.IsNullOrEmpty(address))
                    {
                        address = assetPath;
                    }

                    IncludeAddressable(context, assetPath, address);
                    entries++;
                    if (context.Cancelled)
                        return;
                }
            }

            context.AddressablesStatus = "Scanned " + entries.ToString(CultureInfo.InvariantCulture) + " Addressable entries.";
        }

        private static void IncludeAddressable(ScanContext context, string assetPath, string via)
        {
            if (AssetDatabase.IsValidFolder(assetPath))
            {
                string[] guids = AssetDatabase.FindAssets(string.Empty, new[] { assetPath });
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < guids.Length; i++)
                {
                    string child = AssetDatabase.GUIDToAssetPath(guids[i]);
                    if (string.IsNullOrEmpty(child) || !seen.Add(child))
                        continue;
                    if (AssetDatabase.IsValidFolder(child))
                        continue;

                    AddIncluded(context, child, InclusionReason.Addressable, via);
                    WalkDependencies(context, child, InclusionReason.AddressableDependency);
                }

                return;
            }

            AddIncluded(context, assetPath, InclusionReason.Addressable, via);
            WalkDependencies(context, assetPath, InclusionReason.AddressableDependency);
        }

        private static bool MeasureIncluded(
            ScanContext context,
            List<BuildSizeAsset> assets,
            Dictionary<string, BuildSizeAsset> assetsByPath)
        {
            var paths = new List<string>(context.Included.Count);
            foreach (string path in context.Included.Keys)
                paths.Add(path);

            for (int i = 0; i < paths.Count; i++)
            {
                if ((i % 25) == 0)
                {
                    float t = 0.62f + 0.16f * (i / (float)Math.Max(1, paths.Count));
                    if (Tick(context, t, "Measuring " + paths[i]))
                        return false;
                }

                string path = paths[i];
                if (!ShouldReport(path) || AssetDatabase.IsValidFolder(path))
                    continue;

                IncludedAsset included = context.Included[path];
                var asset = new BuildSizeAsset
                {
                    AssetPath = path,
                    Guid = AssetDatabase.AssetPathToGUID(path),
                    AssetType = Classify(path),
                    DiskBytes = ReadDiskBytes(path),
                    EstimatedMemoryBytes = -1,
                    Reasons = FormatReasons(included.Reasons),
                    IncludedBy = FormatIncludedBy(included),
                    Issues = string.Empty,
                    Detail = string.Empty
                };

                if (asset.AssetType == "Texture")
                {
                    EstimateTexture(context, asset);
                }
                else if (asset.AssetType == "Audio")
                {
                    EstimateAudio(context, asset);
                }

                AccumulateSummary(context, included.Reasons, asset);
                assets.Add(asset);
                assetsByPath[path] = asset;
            }

            return !context.Cancelled;
        }

        private static void EstimateTexture(ScanContext context, BuildSizeAsset asset)
        {
            TextureImporter importer;
            try
            {
                importer = AssetImporter.GetAtPath(asset.AssetPath) as TextureImporter;
            }
            catch (Exception exception)
            {
                AddNote(context, asset.AssetPath + ": texture importer failed (" + exception.Message + ")");
                return;
            }

            if (importer == null)
                return;

            try
            {
                EstimateTextureSettings(context, asset, importer);
            }
            catch (Exception exception)
            {
                AddNote(context, asset.AssetPath + ": texture estimate failed (" + exception.Message + ")");
            }
        }

        private static void EstimateTextureSettings(ScanContext context, BuildSizeAsset asset, TextureImporter importer)
        {
            importer.GetSourceTextureWidthAndHeight(out int width, out int height);
            TextureImporterPlatformSettings platform = importer.GetPlatformTextureSettings(context.TexturePlatform);
            TextureImporterPlatformSettings defaults = importer.GetDefaultPlatformTextureSettings();
            bool overridden = platform.overridden;
            int maxSize = overridden && platform.maxTextureSize > 0 ? platform.maxTextureSize : defaults.maxTextureSize;
            if (maxSize <= 0)
            {
                maxSize = importer.maxTextureSize;
            }

            TextureImporterFormat format = overridden ? platform.format : defaults.format;
            bool crunched = overridden ? platform.crunchedCompression : defaults.crunchedCompression;
            bool uncompressed;
            float bytesPerPixel;
            if (format == TextureImporterFormat.Automatic)
            {
                uncompressed = importer.textureCompression == TextureImporterCompression.Uncompressed;
                if (uncompressed)
                {
                    bool alpha = importer.DoesSourceTextureHaveAlpha();
                    bytesPerPixel = alpha ? 4f : 3f;
                    format = alpha ? TextureImporterFormat.RGBA32 : TextureImporterFormat.RGB24;
                }
                else
                {
                    bytesPerPixel = 1f;
                }
            }
            else
            {
                bytesPerPixel = BytesPerPixel(format.ToString(), out uncompressed);
                if (bytesPerPixel < 0f)
                {
                    bytesPerPixel = 4f;
                    uncompressed = false;
                }
            }

            bool cube = importer.textureShape == TextureImporterShape.TextureCube;
            bool readable = importer.isReadable;
            if (width > 0 && height > 0)
            {
                Fit(ref width, ref height, maxSize);
                if (!uncompressed)
                {
                    width = (width + 3) & ~3;
                    height = (height + 3) & ~3;
                }

                long gpu = (long)Math.Ceiling((double)width * height * bytesPerPixel);
                if (importer.mipmapEnabled)
                {
                    gpu = gpu * 4L / 3L;
                }
                if (cube)
                {
                    gpu *= 6L;
                }

                long cpu = 0;
                if (readable)
                {
                    cpu = (long)width * height * 4L;
                    if (importer.mipmapEnabled)
                    {
                        cpu = cpu * 4L / 3L;
                    }
                    if (cube)
                    {
                        cpu *= 6L;
                    }
                }

                asset.EstimatedMemoryBytes = gpu + cpu;
            }

            asset.Detail = width + "x" + height + " " + format
                + (uncompressed ? " uncompressed" : string.Empty)
                + (crunched ? " crunched" : string.Empty)
                + (importer.mipmapEnabled ? " mips" : string.Empty)
                + (readable ? " read/write" : string.Empty)
                + (cube ? " cubemap" : string.Empty)
                + " (" + context.TexturePlatform + ")";

            if (uncompressed)
            {
                AddIssue(
                    context,
                    asset,
                    asset.AssetPath,
                    asset.DiskBytes,
                    asset.EstimatedMemoryBytes,
                    SeverityForSize(asset.EstimatedMemoryBytes, asset.DiskBytes, TextureWarningBytes),
                    "uncompressed-texture",
                    "Texture compression is off for " + context.TexturePlatform + ".",
                    null);
            }

            if (readable)
            {
                AddIssue(
                    context,
                    asset,
                    asset.AssetPath,
                    asset.DiskBytes,
                    asset.EstimatedMemoryBytes,
                    SeverityForSize(asset.EstimatedMemoryBytes, asset.DiskBytes, TextureWarningBytes),
                    "read-write-texture",
                    "Read/Write is enabled, so Unity keeps a CPU copy as well as the GPU texture.",
                    null);
            }
        }

        private static void EstimateAudio(ScanContext context, BuildSizeAsset asset)
        {
            AudioImporter importer;
            try
            {
                importer = AssetImporter.GetAtPath(asset.AssetPath) as AudioImporter;
            }
            catch (Exception exception)
            {
                AddNote(context, asset.AssetPath + ": audio importer failed (" + exception.Message + ")");
                return;
            }

            if (importer == null)
                return;

            AudioImporterSampleSettings sample = importer.defaultSampleSettings;
            try
            {
                if (importer.ContainsSampleSettingsOverride(context.AudioPlatform))
                {
                    sample = importer.GetOverrideSampleSettings(context.AudioPlatform);
                }
            }
            catch (Exception exception)
            {
                AddNote(context, asset.AssetPath + ": audio platform settings failed (" + exception.Message + ")");
            }

            bool pcm = sample.compressionFormat == AudioCompressionFormat.PCM;
            bool decompress = sample.loadType == AudioClipLoadType.DecompressOnLoad;
            long pcmBytes = -1;
            if (pcm || decompress)
            {
                pcmBytes = TryGetPcmBytes(asset.AssetPath);
            }

            if (sample.loadType == AudioClipLoadType.Streaming)
            {
                asset.EstimatedMemoryBytes = 0;
            }
            else if (pcm || decompress)
            {
                asset.EstimatedMemoryBytes = pcmBytes;
            }
            else
            {
                asset.EstimatedMemoryBytes = asset.DiskBytes;
            }

            asset.Detail = sample.compressionFormat + ", " + sample.loadType;
            if (pcmBytes >= 0)
            {
                asset.Detail += ", decoded " + BuildSizeText.FormatBytes(pcmBytes);
            }

            if (!pcm && !decompress)
                return;

            var message = new StringBuilder();
            if (pcm)
            {
                message.Append("Compression is PCM, so the clip is stored uncompressed. ");
            }
            if (decompress)
            {
                message.Append("Load type is Decompress On Load, so the clip expands to PCM in memory.");
            }

            AddIssue(
                context,
                asset,
                asset.AssetPath,
                asset.DiskBytes,
                asset.EstimatedMemoryBytes,
                SeverityForSize(asset.EstimatedMemoryBytes, asset.DiskBytes, AudioWarningBytes),
                "uncompressed-audio",
                message.ToString().Trim(),
                null);
        }

        private static long TryGetPcmBytes(string assetPath)
        {
            AudioClip clip = null;
            try
            {
                clip = AssetDatabase.LoadAssetAtPath<AudioClip>(assetPath);
                if (clip == null || clip.samples <= 0 || clip.channels <= 0)
                    return -1;

                return (long)clip.samples * clip.channels * 2L;
            }
            catch (Exception)
            {
                return -1;
            }
            finally
            {
                if (clip != null)
                {
                    try
                    {
                        Resources.UnloadAsset(clip);
                    }
                    catch (Exception)
                    {
                        // The editor may still be previewing this clip.
                    }
                }
            }
        }

        private static bool FindDuplicates(ScanContext context, Dictionary<string, BuildSizeAsset> assetsByPath)
        {
            var bySize = new Dictionary<long, List<string>>();
            string[] paths = context.AllPaths;
            for (int i = 0; i < paths.Length; i++)
            {
                string path = paths[i];
                if (!path.StartsWith("Assets/", StringComparison.Ordinal))
                    continue;
                if (IsEditorOnlyPath(path) || IsGizmosPath(path))
                    continue;
                if (!s_imageExtensions.Contains(Path.GetExtension(path)))
                    continue;

                long size = ReadDiskBytes(path);
                if (size < 64L)
                    continue;

                if (!bySize.TryGetValue(size, out List<string> bucket))
                {
                    bucket = new List<string>();
                    bySize.Add(size, bucket);
                }

                bucket.Add(path);
            }

            int bucketIndex = 0;
            foreach (KeyValuePair<long, List<string>> pair in bySize)
            {
                bucketIndex++;
                if (pair.Value.Count < 2)
                    continue;

                if ((bucketIndex % 10) == 0 && Tick(context, 0.86f, "Hashing " + pair.Value[0]))
                    return false;

                var byHash = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                for (int i = 0; i < pair.Value.Count; i++)
                {
                    if ((i % 8) == 0 && Tick(context, 0.86f, "Hashing " + pair.Value[i]))
                        return false;

                    string absolute = AbsolutePath(pair.Value[i]);
                    string hash = HashFile(absolute);
                    if (hash == null)
                        continue;

                    if (!byHash.TryGetValue(hash, out List<string> group))
                    {
                        group = new List<string>();
                        byHash.Add(hash, group);
                    }

                    group.Add(pair.Value[i]);
                }

                foreach (KeyValuePair<string, List<string>> hashGroup in byHash)
                {
                    if (hashGroup.Value.Count < 2)
                        continue;

                    AddDuplicateGroup(context, assetsByPath, hashGroup.Key, pair.Key, hashGroup.Value);
                }
            }

            return !context.Cancelled;
        }

        private static void AddDuplicateGroup(
            ScanContext context,
            Dictionary<string, BuildSizeAsset> assetsByPath,
            string hash,
            long size,
            List<string> paths)
        {
            paths.Sort(StringComparer.Ordinal);
            var flags = new int[paths.Count];
            int included = 0;
            for (int i = 0; i < paths.Count; i++)
            {
                if (!context.Included.ContainsKey(paths[i]))
                    continue;

                flags[i] = 1;
                included++;
            }

            bool namesDiffer = false;
            string firstName = Path.GetFileName(paths[0]);
            for (int i = 1; i < paths.Count; i++)
            {
                if (!string.Equals(Path.GetFileName(paths[i]), firstName, StringComparison.OrdinalIgnoreCase))
                {
                    namesDiffer = true;
                    break;
                }
            }

            long wasted = included > 1 ? size * (included - 1L) : 0L;
            context.DuplicateGroups.Add(new BuildSizeDuplicateGroup
            {
                Hash = hash,
                DiskBytesEach = size,
                WastedBytes = wasted,
                IncludedCount = included,
                FileNamesDiffer = namesDiffer,
                AssetPaths = paths.ToArray(),
                IncludedFlags = flags
            });

            string message = namesDiffer
                ? "Exact byte-for-byte copy saved under a different file name."
                : "Exact byte-for-byte copy stored in another folder.";

            for (int i = 0; i < paths.Count; i++)
            {
                assetsByPath.TryGetValue(paths[i], out BuildSizeAsset asset);
                string severity = included > 1 && flags[i] == 1 ? "warning" : "info";
                AddIssue(
                    context,
                    asset,
                    paths[i],
                    size,
                    asset != null ? asset.EstimatedMemoryBytes : -1,
                    severity,
                    "duplicate-texture",
                    message,
                    OtherPaths(paths, i));
            }
        }

        private static void FlagUnusedResources(ScanContext context, Dictionary<string, BuildSizeAsset> assetsByPath)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            foreach (string path in context.ResourcesAssets)
            {
                if (!HasIncludedOutsideReferencer(context, path))
                    continue;
                if (used.Add(path))
                {
                    queue.Enqueue(path);
                }
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                if (!seen.Add(current))
                    continue;

                string[] dependencies = GetDirectDependencies(context, current);
                for (int i = 0; i < dependencies.Length; i++)
                {
                    string dependency = dependencies[i];
                    if (string.IsNullOrEmpty(dependency) || dependency == current || IsEditorOnlyPath(dependency))
                        continue;

                    if (context.ResourcesAssets.Contains(dependency))
                    {
                        used.Add(dependency);
                    }
                    if (!seen.Contains(dependency))
                    {
                        queue.Enqueue(dependency);
                    }
                }
            }

            var unused = new List<string>();
            foreach (string path in context.ResourcesAssets)
            {
                if (!used.Contains(path))
                {
                    unused.Add(path);
                }
            }

            unused.Sort(StringComparer.Ordinal);
            for (int i = 0; i < unused.Count; i++)
            {
                string path = unused[i];
                if (!assetsByPath.TryGetValue(path, out BuildSizeAsset asset))
                    continue;

                string message = BuildUnusedMessage(context, path);
                AddIssue(
                    context,
                    asset,
                    path,
                    asset.DiskBytes,
                    asset.EstimatedMemoryBytes,
                    "warning",
                    "unused-resources",
                    message,
                    SampleReferencers(context, path));

                asset.Detail = string.IsNullOrEmpty(asset.Detail) ? message : asset.Detail + " " + message;
            }
        }

        private static bool HasIncludedOutsideReferencer(ScanContext context, string path)
        {
            if (!context.Incoming.TryGetValue(path, out HashSet<string> referencers))
                return false;

            foreach (string referencer in referencers)
            {
                if (context.ResourcesAssets.Contains(referencer))
                    continue;
                if (context.Included.ContainsKey(referencer))
                    return true;
            }

            return false;
        }

        private static string BuildUnusedMessage(ScanContext context, string path)
        {
            string loadKey = ResourcesLoadKey(path).Replace("\"", "'");
            string search = "Search scripts for Resources.Load(\"" + loadKey + "\") before deleting it. String loads are invisible to this scan.";
            if (!context.Incoming.TryGetValue(path, out HashSet<string> referencers) || referencers.Count == 0)
                return "No project asset references this file, but it still ships because it is inside a Resources folder. " + search;

            foreach (string referencer in referencers)
            {
                if (!context.ResourcesAssets.Contains(referencer))
                    return "Referenced only by assets that are not in the player build. Resources includes it anyway. " + search;
            }

            return "Only referenced by other Resources assets that nothing in the build uses. It still ships. " + search;
        }

        private static string SampleReferencers(ScanContext context, string path)
        {
            if (!context.Incoming.TryGetValue(path, out HashSet<string> referencers) || referencers.Count == 0)
                return string.Empty;

            var sample = new List<string>(referencers);
            sample.Sort(StringComparer.Ordinal);
            int count = Math.Min(5, sample.Count);
            return Join(sample, 0, count, " | ");
        }

        private static BuildSizeReport CreateReport(ScanContext context, List<BuildSizeAsset> assets, double seconds)
        {
            var summary = context.Summary;
            summary.IncludedAssetCount = assets.Count;
            summary.TextureWarningBytes = TextureWarningBytes;
            summary.AudioWarningBytes = AudioWarningBytes;
            summary.ScanSeconds = seconds;
            summary.BuildSceneCount = context.BuildScenes.Count;
            summary.UncompressedTextureCount = CountIssues(context.Issues, "uncompressed-texture", "warning");
            summary.UncompressedAudioCount = CountIssues(context.Issues, "uncompressed-audio", "warning");
            summary.ReadWriteTextureCount = CountIssues(context.Issues, "read-write-texture", "warning");
            summary.UnusedResourcesCount = CountIssues(context.Issues, "unused-resources", "warning");
            summary.UnusedResourcesDiskBytes = SumIssueDisk(context.Issues, "unused-resources");

            int shippingGroups = 0;
            long wasted = 0;
            for (int i = 0; i < context.DuplicateGroups.Count; i++)
            {
                long groupWaste = context.DuplicateGroups[i].WastedBytes;
                if (groupWaste <= 0)
                    continue;
                shippingGroups++;
                wasted += groupWaste;
            }

            summary.DuplicateGroupCount = context.DuplicateGroups.Count;
            summary.ShippingDuplicateGroupCount = shippingGroups;
            summary.DuplicateWastedBytes = wasted;

            AddMethodology(context);
            return new BuildSizeReport
            {
                ScannedAtUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ActiveBuildTarget = context.BuildTarget.ToString(),
                IncludedScenesNotInBuild = context.Options.IncludeScenesNotInBuild,
                AddressablesStatus = context.AddressablesStatus ?? string.Empty,
                Summary = summary,
                Notes = context.Notes.ToArray(),
                BuildScenes = context.BuildScenes.ToArray(),
                Assets = assets.ToArray(),
                DuplicateGroups = context.DuplicateGroups.ToArray(),
                Issues = context.Issues.ToArray()
            };
        }

        private static void AddMethodology(ScanContext context)
        {
            context.Notes.Add("DiskBytes is the source file size, not the compressed size inside the player.");
            context.Notes.Add("EstimatedMemoryBytes is texture GPU memory plus a Read/Write CPU copy, and audio runtime memory, for " + context.BuildTarget + ". Other asset types use -1.");
            context.Notes.Add("Uncompressed and Read/Write issues are warnings at or above 256 KB estimated memory (or disk size when memory is unknown). Smaller ones are info.");
            context.Notes.Add("Duplicates are exact file matches (same bytes), including copies saved under different names. Duplicate waste counts extra copies that are actually included.");
            context.Notes.Add(context.Options.IncludeScenesNotInBuild
                ? "Every scene under Assets was used as a build root, so totals are larger than a player that only includes enabled Build Settings scenes."
                : "Only scenes enabled in Build Settings were used as build roots.");
            if (!context.Options.IncludeScenesNotInBuild && context.BuildScenes.Count == 0)
            {
                context.Notes.Add("No enabled scenes were found in Build Settings. Scene dependencies were not included.");
            }
            context.Notes.Add("Unused Resources are files under a Resources folder that are not referenced by the player build. Resources.Load(string) cannot be seen from assets.");
            context.Notes.Add("Reference search covers Assets. Package samples are not treated as referencers unless a build root depends on them.");
            context.Notes.Add("StreamingAssets are included because Unity copies that folder into the player as-is.");
            context.Notes.Add("Plugins that Unity copies because of their folder name are counted only when a build root references them.");
            if (!string.IsNullOrEmpty(context.AddressablesStatus))
            {
                context.Notes.Add(context.AddressablesStatus);
            }
        }

        private static void AccumulateSummary(ScanContext context, InclusionReason reasons, BuildSizeAsset asset)
        {
            BuildSizeSummary summary = context.Summary;
            summary.TotalDiskBytes += asset.DiskBytes;
            if (asset.EstimatedMemoryBytes >= 0)
            {
                summary.TotalEstimatedMemoryBytes += asset.EstimatedMemoryBytes;
            }

            if ((reasons & InclusionReason.Resources) != 0)
            {
                summary.ResourcesDiskBytes += asset.DiskBytes;
                summary.ResourcesAssetCount++;
            }

            bool scene = (reasons & (InclusionReason.BuildScene | InclusionReason.SceneDependency)) != 0;
            bool addressable = (reasons & (InclusionReason.Addressable | InclusionReason.AddressableDependency)) != 0;
            bool resourcesDependency = (reasons & InclusionReason.ResourcesDependency) != 0;
            bool inResources = (reasons & InclusionReason.Resources) != 0;
            if (resourcesDependency && !inResources && !scene && !addressable)
            {
                summary.OnlyResourcesDependencyDiskBytes += asset.DiskBytes;
            }

            if ((reasons & InclusionReason.StreamingAssets) != 0)
            {
                summary.StreamingAssetsDiskBytes += asset.DiskBytes;
            }
        }

        private static void AddIssue(
            ScanContext context,
            BuildSizeAsset asset,
            string path,
            long disk,
            long memory,
            string severity,
            string kind,
            string message,
            string related)
        {
            context.Issues.Add(new BuildSizeIssue
            {
                Severity = severity,
                Kind = kind,
                AssetPath = asset != null ? asset.AssetPath : path,
                DiskBytes = asset != null ? asset.DiskBytes : disk,
                EstimatedMemoryBytes = asset != null ? asset.EstimatedMemoryBytes : memory,
                Message = message ?? string.Empty,
                RelatedPaths = related ?? string.Empty
            });

            if (asset == null)
                return;

            AppendLabel(asset, IssueLabel(kind));
            if (severity == "warning")
            {
                asset.HasWarning = true;
            }
        }

        private static void AppendLabel(BuildSizeAsset asset, string label)
        {
            if (string.IsNullOrEmpty(label))
                return;
            if (string.IsNullOrEmpty(asset.Issues))
            {
                asset.Issues = label;
                return;
            }

            if (HasExactLabel(asset.Issues, label))
                return;

            asset.Issues = asset.Issues + "; " + label;
        }

        private static bool HasExactLabel(string issues, string label)
        {
            int start = 0;
            while (start < issues.Length)
            {
                int separator = issues.IndexOf("; ", start, StringComparison.Ordinal);
                int end = separator < 0 ? issues.Length : separator;
                if (end - start == label.Length && string.Compare(issues, start, label, 0, label.Length, StringComparison.Ordinal) == 0)
                    return true;
                if (separator < 0)
                    break;
                start = separator + 2;
            }

            return false;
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
                    return kind;
            }
        }

        private static void AddIncluded(ScanContext context, string path, InclusionReason reason, string via)
        {
            if (string.IsNullOrEmpty(path))
                return;
            if (IsEditorOnlyPath(path) || IsGizmosPath(path))
                return;
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) && !path.StartsWith("Packages/", StringComparison.Ordinal))
                return;

            if (!context.Included.TryGetValue(path, out IncludedAsset asset))
            {
                asset = new IncludedAsset();
                context.Included.Add(path, asset);
            }

            asset.Reasons |= reason;
            if (string.IsNullOrEmpty(via) || string.Equals(via, path, StringComparison.Ordinal))
                return;
            if (asset.IncludedBy.Contains(via))
                return;
            if (asset.IncludedBy.Count >= IncludedByLimit)
            {
                asset.IncludedByTruncated = true;
                return;
            }

            asset.IncludedBy.Add(via);
        }

        private static void WalkDependencies(ScanContext context, string seed, InclusionReason reason)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            queue.Enqueue(seed);
            seen.Add(seed);

            while (queue.Count > 0)
            {
                string current = queue.Dequeue();
                context.WalkSteps++;
                if ((context.WalkSteps % 400) == 0 && Tick(context, 0.58f, "Dependencies " + current))
                    return;

                string[] dependencies = GetDirectDependencies(context, current);
                for (int i = 0; i < dependencies.Length; i++)
                {
                    string dependency = dependencies[i];
                    if (string.IsNullOrEmpty(dependency) || string.Equals(dependency, current, StringComparison.Ordinal))
                        continue;
                    if (!seen.Add(dependency))
                        continue;

                    AddIncluded(context, dependency, reason, seed);
                    queue.Enqueue(dependency);
                }
            }
        }

        private static string[] GetDirectDependencies(ScanContext context, string path)
        {
            if (context.DirectDependencies.TryGetValue(path, out string[] cached))
                return cached;

            if (string.IsNullOrEmpty(path) || !IsContainer(path))
            {
                string[] empty = Array.Empty<string>();
                context.DirectDependencies[path ?? string.Empty] = empty;
                return empty;
            }

            string[] dependencies = SafeDependencies(context, path);
            context.DirectDependencies[path] = dependencies;
            RecordIncoming(context, path, dependencies);
            return dependencies;
        }

        private static string[] SafeDependencies(ScanContext context, string path)
        {
            try
            {
                return AssetDatabase.GetDependencies(path, false) ?? Array.Empty<string>();
            }
            catch (Exception exception)
            {
                AddNote(context, path + ": dependency read failed (" + exception.Message + ")");
                return Array.Empty<string>();
            }
        }

        private static void RecordIncoming(ScanContext context, string container, string[] dependencies)
        {
            for (int i = 0; i < dependencies.Length; i++)
            {
                string dependency = dependencies[i];
                if (string.IsNullOrEmpty(dependency) || string.Equals(dependency, container, StringComparison.Ordinal))
                    continue;
                if (!context.ResourcesAssets.Contains(dependency))
                    continue;

                if (!context.Incoming.TryGetValue(dependency, out HashSet<string> referencers))
                {
                    referencers = new HashSet<string>(StringComparer.Ordinal);
                    context.Incoming.Add(dependency, referencers);
                }

                referencers.Add(container);
            }
        }

        private static string FormatReasons(InclusionReason reasons)
        {
            var parts = new List<string>(4);
            if ((reasons & InclusionReason.BuildScene) != 0)
            {
                parts.Add("Build scene");
            }
            if ((reasons & InclusionReason.SceneDependency) != 0)
            {
                parts.Add("Scene dependency");
            }
            if ((reasons & InclusionReason.Resources) != 0)
            {
                parts.Add("Resources");
            }
            if ((reasons & InclusionReason.ResourcesDependency) != 0)
            {
                parts.Add("Resources dependency");
            }
            if ((reasons & InclusionReason.Addressable) != 0)
            {
                parts.Add("Addressable");
            }
            if ((reasons & InclusionReason.AddressableDependency) != 0)
            {
                parts.Add("Addressable dependency");
            }
            if ((reasons & InclusionReason.StreamingAssets) != 0)
            {
                parts.Add("StreamingAssets");
            }
            return Join(parts, 0, parts.Count, ", ");
        }

        private static string FormatIncludedBy(IncludedAsset included)
        {
            string text = Join(included.IncludedBy, 0, included.IncludedBy.Count, "; ");
            if (!included.IncludedByTruncated)
                return text;
            if (string.IsNullOrEmpty(text))
                return "...";
            return text + "; ...";
        }

        private static string Classify(string path)
        {
            AssetImporter importer = null;
            try
            {
                importer = AssetImporter.GetAtPath(path);
            }
            catch (Exception)
            {
                importer = null;
            }

            if (importer is TextureImporter)
                return "Texture";
            if (importer is AudioImporter)
                return "Audio";
            if (importer is ModelImporter)
                return "Model";

            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".prefab":
                    return "Prefab";
                case ".unity":
                    return "Scene";
                case ".mat":
                    return "Material";
                case ".asset":
                    return "ScriptableObject";
                case ".controller":
                case ".overridecontroller":
                    return "Animator";
                case ".anim":
                    return "Animation";
                case ".shader":
                case ".shadergraph":
                    return "Shader";
                case ".playable":
                    return "Timeline";
                case ".wav":
                case ".mp3":
                case ".ogg":
                case ".aiff":
                case ".aif":
                case ".flac":
                    return "Audio";
                case ".ttf":
                case ".otf":
                case ".ttc":
                    return "Font";
                case ".mp4":
                case ".mov":
                case ".webm":
                case ".avi":
                case ".m4v":
                    return "Video";
                default:
                    string extension = Path.GetExtension(path);
                    if (string.IsNullOrEmpty(extension))
                        return "File";
                    return extension.TrimStart('.').ToUpperInvariant();
            }
        }

        private static float BytesPerPixel(string format, out bool uncompressed)
        {
            switch (format)
            {
                case "Alpha8":
                case "R8":
                    uncompressed = true;
                    return 1f;
                case "R16":
                case "RG16":
                case "ARGB16":
                case "RGB16":
                case "RGBA16":
                case "RHalf":
                    uncompressed = true;
                    return 2f;
                case "RGB24":
                    uncompressed = true;
                    return 3f;
                case "RGBA32":
                case "ARGB32":
                case "RG32":
                case "RGHalf":
                case "RFloat":
                    uncompressed = true;
                    return 4f;
                case "RGBAHalf":
                case "RGFloat":
                    uncompressed = true;
                    return 8f;
                case "RGBAFloat":
                    uncompressed = true;
                    return 16f;
                case "DXT1":
                case "DXT1Crunched":
                case "ETC_RGB4":
                case "ETC2_RGB4":
                case "PVRTC_RGB4":
                case "PVRTC_RGBA4":
                case "BC4":
                case "EAC_R":
                case "EAC_R_SIGNED":
                    uncompressed = false;
                    return 0.5f;
                case "DXT5":
                case "DXT5Crunched":
                case "ETC2_RGBA8":
                case "ETC2_RGBA8Crunched":
                case "BC5":
                case "BC6H":
                case "BC7":
                case "ASTC_4x4":
                case "EAC_RG":
                case "EAC_RG_SIGNED":
                    uncompressed = false;
                    return 1f;
                case "ASTC_5x5":
                    uncompressed = false;
                    return 16f / 25f;
                case "ASTC_6x6":
                    uncompressed = false;
                    return 16f / 36f;
                case "ASTC_8x8":
                    uncompressed = false;
                    return 0.25f;
                case "ASTC_10x10":
                    uncompressed = false;
                    return 0.16f;
                case "ASTC_12x12":
                    uncompressed = false;
                    return 16f / 144f;
                case "PVRTC_RGB2":
                case "PVRTC_RGBA2":
                    uncompressed = false;
                    return 0.25f;
                default:
                    uncompressed = false;
                    if (format.IndexOf("ASTC", StringComparison.Ordinal) >= 0
                        || format.IndexOf("DXT", StringComparison.Ordinal) >= 0
                        || format.IndexOf("ETC", StringComparison.Ordinal) >= 0
                        || format.IndexOf("PVRTC", StringComparison.Ordinal) >= 0
                        || format.IndexOf("EAC", StringComparison.Ordinal) >= 0
                        || format.IndexOf("Crunch", StringComparison.Ordinal) >= 0
                        || format.IndexOf("BC", StringComparison.Ordinal) >= 0)
                        return 1f;
                    return -1f;
            }
        }

        private static void Fit(ref int width, ref int height, int maxSize)
        {
            if (width <= 0 || height <= 0 || maxSize <= 0)
                return;

            int largest = Math.Max(width, height);
            if (largest <= maxSize)
                return;

            double scale = maxSize / (double)largest;
            width = Math.Max(1, (int)Math.Round(width * scale));
            height = Math.Max(1, (int)Math.Round(height * scale));
        }

        private static string TexturePlatformName(BuildTarget target)
        {
            switch (target)
            {
                case BuildTarget.Android:
                    return "Android";
                case BuildTarget.iOS:
                    return "iPhone";
                case BuildTarget.tvOS:
                    return "tvOS";
                case BuildTarget.WebGL:
                    return "WebGL";
                default:
                    return "Standalone";
            }
        }

        private static string AudioPlatformName(BuildTarget target)
        {
            switch (target)
            {
                case BuildTarget.Android:
                    return "Android";
                case BuildTarget.iOS:
                    return "iOS";
                case BuildTarget.tvOS:
                    return "tvOS";
                case BuildTarget.WebGL:
                    return "WebGL";
                default:
                    return "Standalone";
            }
        }

        private static bool ShouldReport(string path)
        {
            if (string.IsNullOrEmpty(path))
                return false;
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) && !path.StartsWith("Packages/", StringComparison.Ordinal))
                return false;
            if (IsEditorOnlyPath(path) || IsGizmosPath(path))
                return false;

            string extension = Path.GetExtension(path);
            if (string.IsNullOrEmpty(extension))
                return IsStreamingAsset(path);

            switch (extension.ToLowerInvariant())
            {
                case ".cs":
                case ".js":
                case ".boo":
                case ".asmdef":
                case ".asmref":
                case ".pdb":
                case ".mdb":
                case ".rsp":
                    return false;
                default:
                    return true;
            }
        }

        private static bool IsContainer(string path)
        {
            return s_containerExtensions.Contains(Path.GetExtension(path));
        }

        private static bool IsResourcesAsset(string assetPath)
        {
            return HasFolder(assetPath, "Resources") && !IsEditorOnlyPath(assetPath);
        }

        private static bool IsStreamingAsset(string assetPath)
        {
            return HasFolder(assetPath, "StreamingAssets") && !IsEditorOnlyPath(assetPath);
        }

        private static bool IsEditorOnlyPath(string assetPath)
        {
            return HasFolder(assetPath, "Editor") || HasFolder(assetPath, "Editor Default Resources");
        }

        private static bool IsGizmosPath(string assetPath)
        {
            if (HasFolder(assetPath, "Resources"))
                return false;
            return HasFolder(assetPath, "Gizmos");
        }

        private static bool HasFolder(string assetPath, string folderName)
        {
            if (string.IsNullOrEmpty(assetPath))
                return false;

            int start = 0;
            for (int i = 0; i <= assetPath.Length; i++)
            {
                if (i != assetPath.Length && assetPath[i] != '/')
                    continue;

                int length = i - start;
                bool last = i == assetPath.Length;
                if (!last && length == folderName.Length && string.Compare(assetPath, start, folderName, 0, length, StringComparison.Ordinal) == 0)
                    return true;
                start = i + 1;
            }

            return false;
        }

        private static string ResourcesLoadKey(string assetPath)
        {
            const string marker = "/Resources/";
            int index = assetPath.LastIndexOf(marker, StringComparison.Ordinal);
            if (index < 0)
                return assetPath;

            string relative = assetPath.Substring(index + marker.Length);
            return Path.ChangeExtension(relative, null).Replace('\\', '/');
        }

        private static long ReadDiskBytes(string assetPath)
        {
            string absolute = AbsolutePath(assetPath);
            if (string.IsNullOrEmpty(absolute))
                return 0;

            try
            {
                return new FileInfo(absolute).Length;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static string AbsolutePath(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
                return null;

            string root = Directory.GetParent(Application.dataPath).FullName;
            string direct = Path.GetFullPath(Path.Combine(root, assetPath));
            if (File.Exists(direct))
                return direct;

            if (!assetPath.StartsWith("Packages/", StringComparison.Ordinal))
                return null;

            UnityEditor.PackageManager.PackageInfo info;
            try
            {
                info = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(assetPath);
            }
            catch (Exception)
            {
                return null;
            }

            if (info == null || string.IsNullOrEmpty(info.resolvedPath) || string.IsNullOrEmpty(info.assetPath))
                return null;
            if (!PathStartsWith(assetPath, info.assetPath))
                return null;

            string relative = assetPath.Substring(info.assetPath.Length).TrimStart('/');
            string resolved = Path.GetFullPath(Path.Combine(info.resolvedPath, relative));
            return File.Exists(resolved) ? resolved : null;
        }

        private static bool PathStartsWith(string path, string root)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root))
                return false;
            if (!path.StartsWith(root, StringComparison.Ordinal))
                return false;
            return path.Length == root.Length || path[root.Length] == '/';
        }

        private static string HashFile(string absolutePath)
        {
            if (string.IsNullOrEmpty(absolutePath))
                return null;

            try
            {
                using (SHA256 sha = SHA256.Create())
                using (FileStream stream = File.OpenRead(absolutePath))
                {
                    byte[] hash = sha.ComputeHash(stream);
                    return BitConverter.ToString(hash).Replace("-", string.Empty);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string OtherPaths(List<string> paths, int skipIndex)
        {
            var chosen = new List<string>();
            for (int i = 0; i < paths.Count; i++)
            {
                if (i == skipIndex)
                    continue;
                chosen.Add(paths[i]);
                if (chosen.Count == 12)
                    break;
            }

            string text = Join(chosen, 0, chosen.Count, " | ");
            if (paths.Count - 1 > chosen.Count)
            {
                text += " | ...";
            }
            return text;
        }

        private static string Join(List<string> parts, int start, int count, string separator)
        {
            if (parts == null || count <= 0)
                return string.Empty;

            var builder = new StringBuilder();
            int end = Math.Min(parts.Count, start + count);
            for (int i = start; i < end; i++)
            {
                if (i > start)
                {
                    builder.Append(separator);
                }
                builder.Append(parts[i]);
            }

            return builder.ToString();
        }

        private static int CountIssues(List<BuildSizeIssue> issues, string kind, string severity)
        {
            int count = 0;
            for (int i = 0; i < issues.Count; i++)
            {
                BuildSizeIssue issue = issues[i];
                if (issue.Kind == kind && issue.Severity == severity)
                {
                    count++;
                }
            }

            return count;
        }

        private static long SumIssueDisk(List<BuildSizeIssue> issues, string kind)
        {
            long sum = 0;
            for (int i = 0; i < issues.Count; i++)
            {
                if (issues[i].Kind == kind)
                {
                    sum += issues[i].DiskBytes;
                }
            }

            return sum;
        }

        private static string SeverityForSize(long memory, long disk, long threshold)
        {
            long score = memory >= 0 ? memory : disk;
            return score >= threshold ? "warning" : "info";
        }

        private static int CompareAssets(BuildSizeAsset a, BuildSizeAsset b)
        {
            int disk = b.DiskBytes.CompareTo(a.DiskBytes);
            if (disk != 0)
                return disk;
            return string.Compare(a.AssetPath, b.AssetPath, StringComparison.Ordinal);
        }

        private static int CompareIssues(BuildSizeIssue a, BuildSizeIssue b)
        {
            int disk = b.DiskBytes.CompareTo(a.DiskBytes);
            if (disk != 0)
                return disk;
            return string.Compare(a.AssetPath, b.AssetPath, StringComparison.Ordinal);
        }

        private static int CompareGroups(BuildSizeDuplicateGroup a, BuildSizeDuplicateGroup b)
        {
            int wasted = b.WastedBytes.CompareTo(a.WastedBytes);
            if (wasted != 0)
                return wasted;
            return b.DiskBytesEach.CompareTo(a.DiskBytesEach);
        }

        private static bool Tick(ScanContext context, float progress, string message)
        {
            if (context.Progress == null)
                return false;
            if (!context.Progress.Invoke(Mathf.Clamp01(progress), message))
                return false;

            context.Cancelled = true;
            return true;
        }

        private static void AddNote(ScanContext context, string note)
        {
            if (context.NotesTruncated)
                return;
            if (context.Notes.Count >= NoteLimit)
            {
                context.Notes.Add("Further notes were truncated.");
                context.NotesTruncated = true;
                return;
            }

            context.Notes.Add(note);
        }

        private static Type FindType(string fullName)
        {
            return FindLoadedType(fullName);
        }

        private static Type FindLoadedType(string fullName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type found = assemblies[i].GetType(fullName, false);
                if (found != null)
                    return found;
            }

            return null;
        }

        private static IEnumerable ReadEnumerable(object target, string name)
        {
            if (target == null)
                return null;

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type type = target.GetType();
            PropertyInfo property = type.GetProperty(name, flags);
            if (property != null)
                return property.GetValue(target, null) as IEnumerable;

            FieldInfo field = type.GetField(name, flags);
            if (field != null)
                return field.GetValue(target) as IEnumerable;

            return null;
        }

        private static string ReadString(object target, string name)
        {
            if (target == null)
                return null;

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type type = target.GetType();
            PropertyInfo property = type.GetProperty(name, flags);
            if (property != null && property.PropertyType == typeof(string))
                return property.GetValue(target, null) as string;

            FieldInfo field = type.GetField(name, flags);
            if (field != null && field.FieldType == typeof(string))
                return field.GetValue(target) as string;

            return null;
        }

        [Flags]
        private enum InclusionReason
        {
            None = 0,
            BuildScene = 1 << 0,
            SceneDependency = 1 << 1,
            Resources = 1 << 2,
            ResourcesDependency = 1 << 3,
            Addressable = 1 << 4,
            AddressableDependency = 1 << 5,
            StreamingAssets = 1 << 6
        }

        private sealed class IncludedAsset
        {
            public InclusionReason Reasons;
            public readonly List<string> IncludedBy = new List<string>();
            public bool IncludedByTruncated;
        }

        private sealed class ScanContext
        {
            public BuildSizeScanOptions Options;
            public Func<float, string, bool> Progress;
            public bool Cancelled;
            public bool NotesTruncated;
            public int WalkSteps;
            public BuildTarget BuildTarget;
            public string TexturePlatform;
            public string AudioPlatform;
            public string AddressablesStatus;
            public string[] AllPaths = Array.Empty<string>();
            public readonly List<string> Notes = new List<string>();
            public readonly List<string> BuildScenes = new List<string>();
            public readonly HashSet<string> ResourcesAssets = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> StreamingAssets = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, IncludedAsset> Included = new Dictionary<string, IncludedAsset>(StringComparer.Ordinal);
            public readonly Dictionary<string, string[]> DirectDependencies = new Dictionary<string, string[]>(StringComparer.Ordinal);
            public readonly Dictionary<string, HashSet<string>> Incoming = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            public readonly List<BuildSizeIssue> Issues = new List<BuildSizeIssue>();
            public readonly List<BuildSizeDuplicateGroup> DuplicateGroups = new List<BuildSizeDuplicateGroup>();
            public readonly BuildSizeSummary Summary = new BuildSizeSummary();
        }
    }
}
