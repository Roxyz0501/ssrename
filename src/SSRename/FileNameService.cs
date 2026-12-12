using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SSRename
{
    internal static class FileNameService
    {
        private static readonly Regex TimestampPattern = new Regex(
            @"(?<stamp>\d{8}_\d{6}(?:_\d{3})?)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();
        private static readonly char[] TrimChars = { ' ', '.' };

        public static string BuildFileName(string sourcePath, string template, ScreenshotContext context, string language = null)
        {
            var pattern = string.IsNullOrWhiteSpace(template)
                ? "ffxiv_{timestamp}_{character}@{world}_{place}_{weather}_{et}"
                : template.Trim();
            var name = pattern
                .Replace("{character}", CleanToken(context.CharacterName, Localization.T(language, "unknown_character")))
                .Replace("{world}", CleanToken(context.WorldName, Localization.T(language, "unknown_world")))
                .Replace("{place}", CleanToken(context.PlaceName, Localization.T(language, "unknown_place")));
            if (name.Contains("{timestamp}"))
            {
                var match = TimestampPattern.Match(Path.GetFileNameWithoutExtension(sourcePath) ?? string.Empty);
                var timestamp = match.Success ? match.Value : File.GetLastWriteTime(sourcePath).ToString("yyyyMMdd_HHmmss_fff");
                name = name.Replace("{timestamp}", CleanToken(timestamp, Localization.T(language, "unknown_time")));
            }
            name = name
                .Replace("{weather}", CleanToken(context.WeatherName, Localization.T(language, "unknown_weather")))
                .Replace("{et}", CleanToken(context.EorzeaTime, Localization.T(language, "unknown_et")));
            name = CleanToken(name, "ffxiv_screenshot");
            if (name.Length > 180)
                name = name.Substring(0, 180).TrimEnd(' ', '.');
            return name + Path.GetExtension(sourcePath);
        }

        // File.Move on .NET Framework never replaces an existing destination.
        // Its result, not a prior existence check, decides who won a name.
        internal static string MoveToAvailablePath(string destinationFolder, string fileName, string sourcePath,
            string language = null, CancellationToken cancellation = default(CancellationToken), Action<string,string> move = null)
        {
            if (move == null) move = File.Move;
            var source = Path.GetFullPath(sourcePath);
            var folder = Path.GetFullPath(destinationFolder);
            string stem = null, extension = null;
            bool created = false;
            for (var index = 1; index < 10000; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                var candidate = Path.Combine(folder, index == 1 ? fileName : stem + "_" + index + extension);
                if (string.Equals(candidate, source, StringComparison.OrdinalIgnoreCase)) return null;
                if (index > 1 && File.Exists(candidate)) continue;
                try
                {
                    move(source, candidate);
                    return candidate;
                }
                catch (DirectoryNotFoundException) when (!created)
                {
                    // Settings can change or the folder can disappear between shots.
                    cancellation.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(folder);
                    created = true;
                    index--;
                }
                catch (IOException ex) when ((ex.HResult & 0xffff) == 80 || (ex.HResult & 0xffff) == 183)
                {
                    if (index == 1)
                    {
                        stem = Path.GetFileNameWithoutExtension(fileName);
                        extension = Path.GetExtension(fileName);
                    }
                }
            }
            throw new IOException(Localization.T(language, "collision_limit"));
        }

        public static string CleanToken(string value, string fallback)
        {
            if (string.IsNullOrWhiteSpace(value))
                value = fallback;
            value = value.Trim();
            StringBuilder builder = null;
            bool underscore = false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool invalid = char.IsControl(c) || (c < 128 && Array.IndexOf(InvalidChars, c) >= 0);
                if (invalid) c = '_';
                bool repeated = c == '_' && underscore;
                if (builder == null && (invalid || repeated))
                    builder = new StringBuilder(value.Length).Append(value, 0, i);
                if (builder != null && !repeated) builder.Append(c);
                underscore = c == '_';
            }
            var result = (builder == null ? value : builder.ToString()).Trim(TrimChars);
            return string.IsNullOrWhiteSpace(result) ? fallback : result;
        }
    }
}
