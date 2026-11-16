using System;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace BuildSizeAnalyzer
{
    public static class BuildSizeExporter
    {
        public static string[] WriteReport(BuildSizeReport report, string directory)
        {
            if (report == null)
                throw new ArgumentNullException(nameof(report));
            if (string.IsNullOrEmpty(directory))
                throw new ArgumentException("Export directory is required.", nameof(directory));

            Directory.CreateDirectory(directory);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string jsonPath = Path.Combine(directory, "build-size-" + stamp + ".json");
            string assetCsvPath = Path.Combine(directory, "build-size-assets-" + stamp + ".csv");
            string issueCsvPath = Path.Combine(directory, "build-size-issues-" + stamp + ".csv");

            File.WriteAllText(jsonPath, JsonUtility.ToJson(report, true), new UTF8Encoding(false));
            File.WriteAllText(assetCsvPath, BuildAssetCsv(report), new UTF8Encoding(false));
            File.WriteAllText(issueCsvPath, BuildIssueCsv(report), new UTF8Encoding(false));
            return new[] { jsonPath, assetCsvPath, issueCsvPath };
        }

        private static string BuildAssetCsv(BuildSizeReport report)
        {
            var builder = new StringBuilder();
            builder.AppendLine("AssetPath,Guid,AssetType,DiskBytes,EstimatedMemoryBytes,Reasons,IncludedBy,Issues,Detail,HasWarning");
            BuildSizeAsset[] assets = report.Assets ?? Array.Empty<BuildSizeAsset>();
            for (int i = 0; i < assets.Length; i++)
            {
                BuildSizeAsset asset = assets[i];
                builder.Append(Csv(asset.AssetPath));
                builder.Append(',');
                builder.Append(Csv(asset.Guid));
                builder.Append(',');
                builder.Append(Csv(asset.AssetType));
                builder.Append(',');
                builder.Append(asset.DiskBytes.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(asset.EstimatedMemoryBytes.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(Csv(asset.Reasons));
                builder.Append(',');
                builder.Append(Csv(asset.IncludedBy));
                builder.Append(',');
                builder.Append(Csv(asset.Issues));
                builder.Append(',');
                builder.Append(Csv(asset.Detail));
                builder.Append(',');
                builder.Append(asset.HasWarning ? "true" : "false");
                builder.Append('\n');
            }

            return builder.ToString();
        }

        private static string BuildIssueCsv(BuildSizeReport report)
        {
            var builder = new StringBuilder();
            builder.AppendLine("Severity,Kind,AssetPath,DiskBytes,EstimatedMemoryBytes,Message,RelatedPaths");
            BuildSizeIssue[] issues = report.Issues ?? Array.Empty<BuildSizeIssue>();
            for (int i = 0; i < issues.Length; i++)
            {
                BuildSizeIssue issue = issues[i];
                builder.Append(Csv(issue.Severity));
                builder.Append(',');
                builder.Append(Csv(issue.Kind));
                builder.Append(',');
                builder.Append(Csv(issue.AssetPath));
                builder.Append(',');
                builder.Append(issue.DiskBytes.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(issue.EstimatedMemoryBytes.ToString(CultureInfo.InvariantCulture));
                builder.Append(',');
                builder.Append(Csv(issue.Message));
                builder.Append(',');
                builder.Append(Csv(issue.RelatedPaths));
                builder.Append('\n');
            }

            return builder.ToString();
        }

        private static string Csv(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            bool quote = false;
            for (int i = 0; i < value.Length; i++)
            {
                char character = value[i];
                if (character == ',' || character == '"' || character == '\n' || character == '\r')
                {
                    quote = true;
                    break;
                }
            }

            if (!quote)
                return value;

            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }

    /// <summary>
    /// Batch entry point. Does not open a window.
    /// Unity -batchmode -quit -projectPath &lt;project&gt; -executeMethod BuildSizeAnalyzer.BuildSizeAnalyzerCli.Export -buildSizeOutput BuildReports
    /// Add -buildSizeAllScenes to treat every scene under Assets as a build root.
    /// </summary>
    public static class BuildSizeAnalyzerCli
    {
        public const string CommandLine =
            "Unity -batchmode -quit -projectPath <project> -executeMethod BuildSizeAnalyzer.BuildSizeAnalyzerCli.Export -buildSizeOutput BuildReports";

        public static void Export()
        {
            try
            {
                var options = new BuildSizeScanOptions
                {
                    IncludeScenesNotInBuild = HasArgument("-buildSizeAllScenes")
                };

                BuildSizeReport report = BuildSizeScanner.Scan(options, null);
                if (report == null)
                {
                    Debug.LogError("Build Size Analyzer: scan was cancelled.");
                    ExitIfBatch(1);
                    return;
                }

                string[] paths = BuildSizeExporter.WriteReport(report, GetOutputDirectory());
                BuildSizeSummary summary = report.Summary;
                Debug.Log(
                    "Build Size Analyzer: " + summary.IncludedAssetCount.ToString(CultureInfo.InvariantCulture)
                    + " included assets, disk " + summary.TotalDiskBytes.ToString(CultureInfo.InvariantCulture)
                    + " bytes, unused Resources " + summary.UnusedResourcesCount.ToString(CultureInfo.InvariantCulture)
                    + ".\n" + string.Join("\n", paths));
                ExitIfBatch(0);
            }
            catch (Exception exception)
            {
                Debug.LogError("Build Size Analyzer failed.\n" + exception);
                ExitIfBatch(1);
            }
        }

        private static string GetOutputDirectory()
        {
            string root = Directory.GetParent(Application.dataPath).FullName;
            string requested = GetArgumentValue("-buildSizeOutput");
            if (string.IsNullOrEmpty(requested))
                return Path.Combine(root, "BuildReports");

            if (!Path.IsPathRooted(requested))
                return Path.GetFullPath(Path.Combine(root, requested));

            return requested;
        }

        private static bool HasArgument(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static string GetArgumentValue(string name)
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }

            return null;
        }

        private static void ExitIfBatch(int code)
        {
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(code);
            }
        }
    }
}
