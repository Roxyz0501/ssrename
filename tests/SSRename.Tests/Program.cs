using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace SSRename.Tests
{
    internal static class Program
    {
        private static int failures;

        [STAThread]
        private static int Main()
        {
            Run("standalone and portal language, tabs, update events and drawing", TestPluginTabs);
            Run("CSV quoted fields", TestCsv);
            Run("game data and weather", TestGameData);
            Run("file name format", TestFileName);
            Run("collision suffix and competing output creator", TestCollision);
            Run("watcher integration", TestWatcher);
            Run("burst, duplicate events, collisions and capture-time metadata", TestBurst);
            Run("same source reused during notification", TestPathReuse);
            Run("empty and locked file, duplicate after move", TestSlowWriter);
            Run("stop drains workers and drops queued jobs before restart", TestBurstStop);
            Run("real watcher burst in the default same-folder mode", TestLiveBurst);
            Run("support link launch and safe failure", TestSupportLink);
            Run("OS language mapping and fallback", TestLocalization);
            Run("SemVer comparison", TestSemVersion);
            Run("GitHub stable release parsing", TestReleaseParsing);
            Run("latest release HEAD avoids REST when current", TestLatestReleaseHead);
            Run("rate-limited release uses pinned tag assets without retries", TestRateLimitedReleaseFallback);
            Run("latest release redirect rejects another repository", TestLatestReleaseRedirectValidation);
            Run("release API rejects mismatched tag and asset origin", TestReleaseApiValidation);
            Run("SHA-256 verification", TestHashVerification);
            Run("ZIP destination validation", TestZipPaths);
            Run("corrupt update asset rejection", TestCorruptAsset);
            Run("update ZIP duplicate and metadata limits", TestUpdateZipLimits);
            Run("update ZIP required SHA and cancellation", TestUpdateZipShaAndCancellation);
            Run("update stage reuse, expiry, and cap", TestUpdateStageRetention);
            Run("updater backup and rollback", TestUpdaterRollback);
            Run("built release ZIP integration", TestBuiltReleasePackage);
            Run("legacy Config language initialization", TestLegacyConfig);
            Run("settings no-op and fixed cadence", TestSettingsCadence);
            Run("settings final flush and reload", TestSettingsFinalFlush);
            Run("settings failed save preserves file and dirty state", TestSettingsFailureRetry);
            Run("watcher stop waits and preserves source", TestWatcherStop);
            Console.WriteLine(failures == 0 ? "All SSRename tests passed." : failures + " test(s) failed.");
            return failures == 0 ? 0 : 1;
        }

        private static T Field<T>(object target, string name)
        {
            return (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
        }

        private static void TestPluginTabs()
        {
            var settings = new PluginSettings { Language = "ja" };
            using (var view = new SettingsControl(settings))
            {
                view.SettingsChanged += delegate { view.ApplyTo(settings); };
                foreach (var code in new[] { "ko", "zh-CN", "en", "ja", "ja" })
                {
                    var language = Field<Roxyz.Act.UI.PluginLanguagePage>(view, "languagePage");
                    Field<System.Windows.Forms.ComboBox>(language, "selector").SelectedIndex = Array.IndexOf(Roxyz.Act.UI.PluginLanguagePage.Codes, code);
                    Equal(code, settings.Language);
                }
                var tabs = Field<Roxyz.Act.UI.PluginTabs>(view, "tabs");
                var support = tabs.TabPages[tabs.TabCount - 1];
                tabs.AddContentPage(new System.Windows.Forms.TabPage("Extra"));
                True(tabs.TabPages[tabs.TabCount - 1] == support, "support moved");
                var updates = Field<Roxyz.Act.UI.PluginUpdatePage>(view, "updates");
                var release = new ReleaseInfo();
                int events = 0;
                view.CheckUpdatesRequested += delegate { events++; };
                view.InstallUpdateRequested += value => { True(value == release, "wrong release"); events++; };
                view.SkipUpdateRequested += value => { True(value == release, "wrong skip"); events++; };
                view.SetUpdateState(new UpdateUiState { CanInstall = true, CanSkip = true, Release = release, CurrentVersion = "1.0.3", LatestVersion = "1.0.5", Notes = "notes", MessageKey = "update_available" });
                tabs.SelectedTab = updates;
                foreach (var name in new[] { "checkNow", "updateNow", "later" })
                    Field<System.Windows.Forms.Button>(updates, name).PerformClick();
                Equal(3, events);
                foreach (var code in new[] { "en", "en", "ko", "zh-CN", "ja", "en" })
                {
                    updates.SetLanguage(code);
                    updates.Size = new System.Drawing.Size(360,440);
                    using (var bitmap = new System.Drawing.Bitmap(updates.Width, updates.Height))
                        updates.DrawToBitmap(bitmap, updates.ClientRectangle);
                }
                foreach (var code in new[] { "en", "en", "ko", "zh-CN", "ja", "en" })
                {
                    view.SetHostedLanguage(code);
                    Equal(code, view.Language);
                    Equal(3, Field<Roxyz.Act.UI.PluginTabs>(view, "tabs").TabCount);
                    view.ApplyTo(settings); Equal("ja", settings.Language);
                    view.SetHostedLanguage(code);
                }
                view.SetHostedLanguage(null);
                Equal("ja", view.Language);
                Equal(6, Field<Roxyz.Act.UI.PluginTabs>(view, "tabs").TabCount);
            }
        }

        private static void TestCsv()
        {
            var fields = GameDataService.ParseCsvLine("1,\"場所,詳細\",\"a\"\"b\"");
            Equal(3, fields.Count);
            Equal("場所,詳細", fields[1]);
            Equal("a\"b", fields[2]);
            var prefix = GameDataService.ParseCsvLine("1,\"two, parts\",unused", 2);
            Equal(2, prefix.Count);
            Equal("two, parts", prefix[1]);
        }

        private static void TestGameData()
        {
            var data = new GameDataService();
            True(!string.IsNullOrWhiteSpace(data.GetPlaceName(128)), "territory 128 has no place name");
            var weather = data.GetWeatherName(128, new DateTime(2026, 7, 31, 0, 0, 0, DateTimeKind.Utc));
            True(weather != "天気不明" && weather != "天気なし", "weather was not resolved: " + weather);
            Equal("ET0000", GameDataService.GetEorzeaTime(new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        }

        private static void TestFileName()
        {
            var context = Context();
            context.PlaceName = "場所:東";
            var value = FileNameService.BuildFileName(
                @"C:\screenshots\ffxiv_20260731_142530_123.png",
                "ffxiv_{timestamp}_{character}@{world}_{place}_{weather}_{et}", context);
            Equal("ffxiv_20260731_142530_123_Taro Yamada@Chocobo_場所_東_快晴_ET1842.png", value);
            Equal("A_B_C", FileNameService.CleanToken(" .A:__*B\u0002?C. ", "missing"));
            Equal("missing", FileNameService.CleanToken(" ... ", "missing"));
        }

        private static void TestCollision()
        {
            var root = NewTemporaryRoot();
            try
            {
                var source = Path.Combine(root, "source.png");
                var existing = Path.Combine(root, "target.png");
                File.WriteAllText(source, "source");
                File.WriteAllText(existing, "existing");
                Equal(Path.Combine(root, "target_2.png"), FileNameService.MoveToAvailablePath(root, "target.png", source));
                Equal("existing", File.ReadAllText(existing));
                Equal<string>(null, FileNameService.MoveToAvailablePath(root, "target.png", existing));
                var missing = Path.Combine(root, "new");
                Equal(Path.Combine(missing, "target.png"), FileNameService.MoveToAvailablePath(missing, "target.png", existing));
                Equal("existing", File.ReadAllText(Path.Combine(missing, "target.png")));
                var competitors = 0;
                var moved = FileNameService.MoveToAvailablePath(root, "race.png", Path.Combine(missing, "target.png"),
                    "en", CancellationToken.None, (a,b) =>
                    {
                        if (++competitors <= 2) File.WriteAllText(b, "other");
                        File.Move(a,b);
                    });
                Equal(Path.Combine(root, "race_3.png"), moved);
                Equal("other", File.ReadAllText(Path.Combine(root, "race.png")));
                Equal("other", File.ReadAllText(Path.Combine(root, "race_2.png")));
                Equal("existing", File.ReadAllText(moved));
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestWatcher()
        {
            var root = NewTemporaryRoot();
            var sourceFolder = Path.Combine(root, "source");
            var destinationFolder = Path.Combine(root, "destination");
            Directory.CreateDirectory(sourceFolder);
            var completed = new ManualResetEvent(false);
            string movedTo = null;
            try
            {
                using (var watcher = new ScreenshotWatcher())
                {
                    watcher.FileRenamed += delegate(string oldPath, string newPath) { movedTo = newPath; completed.Set(); };
                    watcher.Restart(new PluginSettings
                    {
                        RenameEnabled = true,
                        ScreenshotFolder = sourceFolder,
                        UseScreenshotFolderAsDestination = false,
                        DestinationFolder = destinationFolder,
                        FileNameTemplate = "ffxiv_{timestamp}_{character}@{world}_{place}_{weather}_{et}"
                    }, Context);
                    var original = Path.Combine(sourceFolder, "ffxiv_20260731_142530_123.png");
                    File.WriteAllBytes(original, new byte[] { 1, 2, 3, 4 });
                    watcher.NotifyCreatedForTests(original);
                    True(completed.WaitOne(TimeSpan.FromSeconds(8)), "watcher timed out");
                    True(!File.Exists(original), "source was not moved");
                    True(File.Exists(movedTo), "destination does not exist");
                }
            }
            finally { completed.Dispose(); Directory.Delete(root, true); }
        }

        private static void TestBurst()
        {
            var root = NewTemporaryRoot();
            try
            {
                var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
                var sentinel = Path.Combine(output, "old.png");
                File.WriteAllText(sentinel, "keep");
                var files = Enumerable.Range(0, 48).Select(i => Path.Combine(root, i + ".png")).ToArray();
                foreach (var file in files) File.WriteAllText(file, Path.GetFileName(file));
                int waits = 0, snapshots = 0, moves = 0, errors = 0;
                using (var gate = new ManualResetEventSlim(false))
                using (var watcher = new ScreenshotWatcher((path, timeout, token) =>
                {
                    Interlocked.Increment(ref waits);
                    return gate.Wait(5000, token);
                }))
                {
                    var ctx = Context(); ctx.PlaceName = "old";
                    var settings = new PluginSettings { ScreenshotFolder = root, UseScreenshotFolderAsDestination = false,
                        DestinationFolder = output, FileNameTemplate = "{place}" };
                    watcher.FileRenamed += (a,b) => Interlocked.Increment(ref moves);
                    watcher.StatusChanged += (message,error) => { if (error) Interlocked.Increment(ref errors); };
                    watcher.Restart(settings, () => { Interlocked.Increment(ref snapshots); return ctx; });
                    foreach (var file in files)
                    {
                        watcher.NotifyCreatedForTests(file);
                        watcher.NotifyCreatedForTests(file.ToUpperInvariant());
                    }
                    Equal(4, watcher.ActiveJobCount);
                    ctx = Context();
                    settings.FileNameTemplate = "later";
                    watcher.UpdateSettings(settings);
                    gate.Set();
                    True(SpinWait.SpinUntil(() => watcher.ActiveJobCount == 0, 8000), "burst did not drain");
                    Equal(0, errors); Equal(files.Length, moves); Equal(files.Length, waits); Equal(files.Length, snapshots);
                    Equal("keep", File.ReadAllText(sentinel));
                    var result = Directory.GetFiles(output, "old_*.png").Select(File.ReadAllText).ToArray();
                    Equal(files.Length, result.Length);
                    True(new HashSet<string>(result).SetEquals(files.Select(Path.GetFileName)), "lost or overwritten image");
                }
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestPathReuse()
        {
            var root = NewTemporaryRoot();
            try
            {
                var source = Path.Combine(root, "capture.png");
                int moves = 0;
                using (var watcher = new ScreenshotWatcher())
                {
                    watcher.FileRenamed += (a,b) =>
                    {
                        if (Interlocked.Increment(ref moves) == 1)
                            File.WriteAllText(source, "second");
                    };
                    watcher.Restart(new PluginSettings { ScreenshotFolder = root, FileNameTemplate = "same" }, Context);
                    File.WriteAllText(source, "first");
                    True(SpinWait.SpinUntil(() => Volatile.Read(ref moves) == 2 && watcher.ActiveJobCount == 0, 8000), "reused path lost");
                    Equal("first", File.ReadAllText(Path.Combine(root, "same.png")));
                    Equal("second", File.ReadAllText(Path.Combine(root, "same_2.png")));
                    Equal(2, moves);
                }
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestSlowWriter()
        {
            var root = NewTemporaryRoot();
            try
            {
                var source = Path.Combine(root, "slow.bmp");
                int moves = 0, errors = 0;
                using (var watcher = new ScreenshotWatcher())
                {
                    watcher.FileRenamed += (a,b) => Interlocked.Increment(ref moves);
                    watcher.StatusChanged += (message,error) => { if (error) Interlocked.Increment(ref errors); };
                    watcher.Restart(new PluginSettings { ScreenshotFolder = root, FileNameTemplate = "result" }, Context);
                    File.WriteAllBytes(source, new byte[0]);
                    True(SpinWait.SpinUntil(() => watcher.ActiveJobCount == 1, 3000), "empty file not queued");
                    Thread.Sleep(180);
                    using (var writing = new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.Read))
                    {
                        writing.WriteByte(1); writing.Flush();
                        watcher.NotifyCreatedForTests(source);
                        Thread.Sleep(200);
                        Equal(0, moves);
                        writing.WriteByte(2);
                    }
                    True(SpinWait.SpinUntil(() => watcher.ActiveJobCount == 0, 4000), "still waiting on closed file");
                    watcher.NotifyCreatedForTests(source);
                    True(SpinWait.SpinUntil(() => watcher.ActiveJobCount == 0, 1500), "stale notification waited for future shot");
                    Equal(1, moves); Equal(0, errors);
                    True(BytesEqual(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(root, "result.bmp"))), "incomplete image");
                }
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestBurstStop()
        {
            var root = NewTemporaryRoot();
            try
            {
                var files = Enumerable.Range(0, 24).Select(i => Path.Combine(root, i + ".jpeg")).ToArray();
                foreach (var file in files) File.WriteAllText(file, "original");
                int entered = 0, moved = 0;
                using (var watcher = new ScreenshotWatcher((path, timeout, token) =>
                {
                    if (path.EndsWith("fresh.jpeg")) return true;
                    Interlocked.Increment(ref entered);
                    token.WaitHandle.WaitOne(5000);
                    token.ThrowIfCancellationRequested();
                    return true;
                }))
                {
                    var settings = new PluginSettings { ScreenshotFolder = root, FileNameTemplate = "renamed" };
                    watcher.FileRenamed += (a,b) => Interlocked.Increment(ref moved);
                    watcher.Restart(settings, Context);
                    foreach (var file in files) watcher.NotifyCreatedForTests(file);
                    True(SpinWait.SpinUntil(() => Volatile.Read(ref entered) >= 1, 3000), "worker not started");
                    watcher.Stop();
                    Equal(0, watcher.ActiveJobCount); Equal(0, moved);
                    True(entered <= 4 && files.All(File.Exists), "queued work ran after stop");
                    var fresh = Path.Combine(root, "fresh.jpeg");
                    File.WriteAllText(fresh, "fresh");
                    watcher.Restart(settings, Context);
                    watcher.NotifyCreatedForTests(fresh);
                    True(SpinWait.SpinUntil(() => watcher.ActiveJobCount == 0, 3000), "restart stalled");
                    Equal(1, moved); True(files.All(File.Exists), "past generation ran after restart");
                }
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestLiveBurst()
        {
            var root = NewTemporaryRoot();
            try
            {
                const int count = 32;
                int moves = 0, errors = 0;
                using (var watcher = new ScreenshotWatcher())
                {
                    watcher.FileRenamed += (a,b) => Interlocked.Increment(ref moves);
                    watcher.StatusChanged += (message,error) => { if (error) Interlocked.Increment(ref errors); };
                    watcher.Restart(new PluginSettings { ScreenshotFolder = root }, Context);
                    for (int i = 0; i < count; ++i)
                        File.WriteAllText(Path.Combine(root, "ffxiv_20260731_142530_" + i.ToString("000") + ".png"), i.ToString());
                    True(SpinWait.SpinUntil(() => Volatile.Read(ref moves) == count && watcher.ActiveJobCount == 0, 10000), "real burst did not drain");
                    watcher.Stop();
                    Equal(count, moves); Equal(0, errors);
                    var output = Directory.GetFiles(root, "*Chocobo*.png");
                    Equal(count, output.Length);
                    Equal(count, output.Select(File.ReadAllText).Distinct().Count());
                }
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestSupportLink()
        {
            var calls = 0;
            ProcessStartInfo captured = null;
            string error;
            var opened = ExternalLinkService.TryOpenSupportPage(delegate(ProcessStartInfo startInfo)
            {
                calls++;
                captured = startInfo;
                return null;
            }, out error);
            True(opened, "support link was rejected: " + error);
            Equal(1, calls);
            Equal(ExternalLinkService.SupportUrl, captured.FileName);
            True(captured.UseShellExecute, "support link does not use the default browser");

            var failed = ExternalLinkService.TryOpenSupportPage(delegate(ProcessStartInfo startInfo)
            {
                throw new InvalidOperationException("browser unavailable");
            }, out error);
            True(!failed, "launcher failure was reported as success");
            True(!string.IsNullOrWhiteSpace(error) && error.Contains("browser unavailable"), "failure message was not preserved");
        }

        private static void TestLocalization()
        {
            Equal(Localization.Japanese, Localization.FromCulture(new CultureInfo("ja-JP")));
            Equal(Localization.ChineseSimplified, Localization.FromCulture(new CultureInfo("zh-TW")));
            Equal(Localization.Korean, Localization.FromCulture(new CultureInfo("ko-KR")));
            Equal(Localization.English, Localization.FromCulture(new CultureInfo("fr-FR")));
            Equal("Update", Localization.T("unsupported", "update_button"));
            Equal("支援", Localization.T(Localization.Japanese, "tab_support"));
            Equal("Support", Localization.T(Localization.English, "tab_support"));
            Equal("支持", Localization.T(Localization.ChineseSimplified, "tab_support"));
            Equal("후원", Localization.T(Localization.Korean, "tab_support"));
            True(Localization.T(Localization.Japanese, "update_rate_limited").Contains("制限中"), "Japanese rate-limit text missing");
            True(Localization.T(Localization.ChineseSimplified, "update_rate_limited").Contains("限制"), "Chinese rate-limit text missing");
            True(Localization.T(Localization.Korean, "update_rate_limited").Contains("제한"), "Korean rate-limit text missing");
        }

        private static void TestSemVersion()
        {
            SemVersion one, newer, prerelease;
            True(SemVersion.TryParse("v1.2.3", out one), "v-prefixed SemVer failed");
            True(SemVersion.TryParse("1.3.0", out newer), "SemVer failed");
            True(SemVersion.TryParse("1.3.0-beta.1", out prerelease), "prerelease failed");
            True(newer.CompareTo(one) > 0, "new version was not greater");
            True(prerelease.CompareTo(newer) < 0, "prerelease was not lower than stable");
            SemVersion invalid; True(!SemVersion.TryParse("release-one", out invalid), "invalid tag was accepted");
        }

        private static void TestReleaseParsing()
        {
            var json = "[" +
                "{\"tag_name\":\"v2.0.0-beta.1\",\"name\":\"beta\",\"body\":\"x\",\"draft\":false,\"prerelease\":true,\"assets\":[]}," +
                "{\"tag_name\":\"v1.2.0\",\"name\":\"stable\",\"body\":\"notes\",\"draft\":false,\"prerelease\":false,\"assets\":[{\"name\":\"SSRename-1.2.0.zip\",\"browser_download_url\":\"https://github.com/owner/repo/releases/download/v1.2.0/SSRename-1.2.0.zip\",\"size\":123}]}," +
                "{\"tag_name\":\"v9.0.0\",\"name\":\"draft\",\"body\":\"x\",\"draft\":true,\"prerelease\":false,\"assets\":[]}]";
            var release = GitHubReleaseParser.ParseLatestStable(json);
            Equal("1.2.0", release.Version.ToString());
            Equal(1, release.Assets.Count);
            Equal("notes", release.Body);
            try { GitHubReleaseParser.ParseLatestStable("{bad json}"); throw new InvalidOperationException("invalid JSON was accepted"); }
            catch (Exception ex) { True(!(ex is InvalidOperationException) || ex.Message != "invalid JSON was accepted", "invalid JSON was accepted"); }
        }

        private static void TestLatestReleaseHead()
        {
            var handler = new FakeHttpHandler(delegate(HttpRequestMessage request)
            {
                if (request.Method == HttpMethod.Head && request.RequestUri.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal))
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                    redirect.Headers.Location = new Uri("https://github.com/Roxyz0501/ssrename/releases/tag/v1.0.4");
                    return redirect;
                }
                if (request.Method == HttpMethod.Head && request.RequestUri.AbsolutePath.EndsWith("/v1.0.4", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK);
                throw new InvalidOperationException("Same-version check unexpectedly requested the REST API.");
            });
            using (var client = new GitHubUpdateClient(handler))
            {
                SemVersion current; SemVersion.TryParse("1.0.4", out current);
                var result = client.CheckAsync(current, null, CancellationToken.None).GetAwaiter().GetResult();
                Equal(UpdateCheckStatus.UpToDate, result.Status);
                Equal(0, handler.RestRequests);
                Equal(2, handler.Requests);
            }
        }

        private static void TestRateLimitedReleaseFallback()
        {
            foreach (var limitStatus in new[] { HttpStatusCode.Forbidden, (HttpStatusCode)429 })
            {
                var handler = new FakeHttpHandler(delegate(HttpRequestMessage request)
                {
                    if (request.Method == HttpMethod.Head && request.RequestUri.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal))
                    {
                        var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                        redirect.Headers.Location = new Uri("https://github.com/Roxyz0501/ssrename/releases/tag/v1.0.5");
                        return redirect;
                    }
                    if (request.Method == HttpMethod.Head) return new HttpResponseMessage(HttpStatusCode.OK);
                    return new HttpResponseMessage(limitStatus);
                });
                using (var client = new GitHubUpdateClient(handler))
                {
                    SemVersion current; SemVersion.TryParse("1.0.4", out current);
                    var result = client.CheckAsync(current, null, CancellationToken.None).GetAwaiter().GetResult();
                    Equal(UpdateCheckStatus.AvailableRateLimited, result.Status);
                    Equal("1.0.5", result.Release.Version.ToString());
                    Equal("SSRename-1.0.5.zip", result.Release.Assets[0].Name);
                    Equal("SHA256SUMS.txt", result.Release.Assets[1].Name);
                    True(result.Release.Assets[0].DownloadUrl.StartsWith("https://github.com/Roxyz0501/ssrename/releases/download/v1.0.5/", StringComparison.Ordinal), "fallback asset was not tag-pinned");
                    Equal(1, handler.RestRequests);
                    Equal(3, handler.Requests);
                }
            }
        }

        private static void TestLatestReleaseRedirectValidation()
        {
            var handler = new FakeHttpHandler(delegate(HttpRequestMessage request)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                redirect.Headers.Location = new Uri("https://github.com/someone-else/ssrename/releases/tag/v9.9.9");
                return redirect;
            });
            using (var client = new GitHubUpdateClient(handler))
            {
                SemVersion current; SemVersion.TryParse("1.0.4", out current);
                var result = client.CheckAsync(current, null, CancellationToken.None).GetAwaiter().GetResult();
                Equal(UpdateCheckStatus.Failed, result.Status);
                Equal(0, handler.RestRequests);
            }
        }

        private static void TestReleaseApiValidation()
        {
            var responses = new[]
            {
                "{\"tag_name\":\"v1.0.6\",\"name\":\"wrong tag\",\"body\":\"\",\"draft\":false,\"prerelease\":false,\"assets\":[]}",
                "{\"tag_name\":\"v1.0.5\",\"name\":\"bad asset\",\"body\":\"\",\"draft\":false,\"prerelease\":false,\"assets\":[{\"name\":\"SSRename-1.0.5.zip\",\"browser_download_url\":\"https://github.com/someone-else/ssrename/releases/download/v1.0.5/SSRename-1.0.5.zip\",\"size\":10},{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"https://github.com/Roxyz0501/ssrename/releases/download/v1.0.5/SHA256SUMS.txt\",\"size\":10}]}"
            };
            foreach (var json in responses)
            {
                var handler = new FakeHttpHandler(delegate(HttpRequestMessage request)
                {
                    if (request.Method == HttpMethod.Head && request.RequestUri.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal))
                    {
                        var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                        redirect.Headers.Location = new Uri("https://github.com/Roxyz0501/ssrename/releases/tag/v1.0.5");
                        return redirect;
                    }
                    if (request.Method == HttpMethod.Head) return new HttpResponseMessage(HttpStatusCode.OK);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
                });
                using (var client = new GitHubUpdateClient(handler))
                {
                    SemVersion current; SemVersion.TryParse("1.0.4", out current);
                    Equal(UpdateCheckStatus.Failed, client.CheckAsync(current, null, CancellationToken.None).GetAwaiter().GetResult().Status);
                    Equal(1, handler.RestRequests);
                }
            }
        }

        private sealed class FakeHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> responder;
            public int Requests { get; private set; }
            public int RestRequests { get; private set; }
            public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) { this.responder = responder; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests++;
                if (request.RequestUri.Host == "api.github.com") RestRequests++;
                return Task.FromResult(responder(request));
            }
        }

        private static void TestHashVerification()
        {
            var root = NewTemporaryRoot();
            try
            {
                var path = Path.Combine(root, "asset.zip"); File.WriteAllText(path, "SSRename");
                var hash = HashVerifier.ComputeSha256(path);
                True(HashVerifier.VerifySha256(path, hash.ToUpperInvariant()), "valid hash failed");
                True(!HashVerifier.VerifySha256(path, new string('0', 64)), "bad hash passed");
                Equal(hash, HashVerifier.FindHashForAsset(hash + "  asset.zip\n", "asset.zip"));
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestZipPaths()
        {
            var root = NewTemporaryRoot();
            try
            {
                True(UpdatePackageValidator.IsSafeEntryPath(root, "SSRename.dll"), "valid entry rejected");
                True(!UpdatePackageValidator.IsSafeEntryPath(root, "../SSRename.dll"), "traversal accepted");
                True(!UpdatePackageValidator.IsSafeEntryPath(root, "folder/SSRename.dll"), "nested entry accepted");
                True(UpdatePackageService.IsAllowedGitHubUri(new Uri("https://github.com/owner/repo/releases/download/v1/a.zip")), "GitHub URL rejected");
                True(!UpdatePackageService.IsAllowedGitHubUri(new Uri("http://github.com/a.zip")), "HTTP accepted");
                True(!UpdatePackageService.IsAllowedGitHubUri(new Uri("https://example.com/a.zip")), "arbitrary host accepted");
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestCorruptAsset()
        {
            var root = NewTemporaryRoot();
            try
            {
                var path = Path.Combine(root, "broken.zip"); File.WriteAllText(path, "not a zip");
                try
                {
                    UpdatePackageValidator.ValidateAndExtract(path, Path.Combine(root, "out"), null, new string('0', 64), CancellationToken.None);
                    throw new InvalidOperationException("corrupt asset was accepted");
                }
                catch (InvalidDataException) { }
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestUpdateZipLimits()
        {
            Throws<InvalidDataException>(delegate
            {
                UpdatePackageValidator.ValidateEntryMetadata(new[]
                {
                    new UpdatePackageValidator.EntryMetadata { Name = "SSRename.dll", Length = 1 },
                    new UpdatePackageValidator.EntryMetadata { Name = "ssrename.DLL", Length = 1 }
                });
            }, "duplicate names were accepted");

            Throws<InvalidDataException>(delegate
            {
                UpdatePackageValidator.ValidateEntryMetadata(new[]
                {
                    new UpdatePackageValidator.EntryMetadata { Name = "SSRename.dll", Length = UpdatePackageValidator.MaximumEntryBytes + 1 }
                });
            }, "oversized per-entry metadata was accepted");

            Throws<InvalidDataException>(delegate
            {
                UpdatePackageValidator.ValidateEntryMetadata(new[]
                {
                    new UpdatePackageValidator.EntryMetadata { Name = "SSRename.dll", Length = 9L * 1024L * 1024L },
                    new UpdatePackageValidator.EntryMetadata { Name = "SSRename.pdb", Length = 9L * 1024L * 1024L },
                    new UpdatePackageValidator.EntryMetadata { Name = "SSRename.Updater.exe", Length = 9L * 1024L * 1024L }
                });
            }, "oversized total expansion metadata was accepted");

            Throws<InvalidDataException>(delegate
            {
                UpdatePackageValidator.ValidateEntryMetadata(new[]
                {
                    new UpdatePackageValidator.EntryMetadata { Name = "SSRename.dll", Length = 1 },
                    new UpdatePackageValidator.EntryMetadata { Name = "SSRename.pdb", Length = 1 },
                    new UpdatePackageValidator.EntryMetadata { Name = "SSRename.Updater.exe", Length = 1 },
                    new UpdatePackageValidator.EntryMetadata { Name = "README.md", Length = 1 },
                    new UpdatePackageValidator.EntryMetadata { Name = "THIRD_PARTY_DATA.md", Length = 1 },
                    new UpdatePackageValidator.EntryMetadata { Name = "extra.txt", Length = 1 }
                });
            }, "too many entries were accepted");

            var root = NewTemporaryRoot();
            try
            {
                var zip = Path.Combine(root, "duplicate.zip");
                CreateZip(zip, new[] { "SSRename.dll", "SSRename.dll" });
                Throws<InvalidDataException>(delegate
                {
                    UpdatePackageValidator.ValidateAndExtract(zip, Path.Combine(root, "out"), null, HashVerifier.ComputeSha256(zip), CancellationToken.None);
                }, "duplicate ZIP entries were accepted");
                True(!Directory.Exists(Path.Combine(root, "out")), "files were written before complete ZIP prevalidation");
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestUpdateZipShaAndCancellation()
        {
            var root = NewTemporaryRoot();
            try
            {
                var zip = Path.Combine(root, "tiny.zip");
                CreateZip(zip, new[] { "SSRename.dll" });
                Throws<InvalidDataException>(delegate
                {
                    UpdatePackageValidator.ValidateAndExtract(zip, Path.Combine(root, "no-hash"), null, null, CancellationToken.None);
                }, "missing package SHA-256 was accepted");
                Throws<InvalidDataException>(delegate { UpdatePackageService.GetRequiredPackageHash("", "SSRename-1.0.4.zip"); }, "missing manifest entry was accepted");
                var validHash = new string('a', 64);
                Equal(validHash, UpdatePackageService.GetRequiredPackageHash(validHash + "  SSRename-1.0.4.zip\n", "SSRename-1.0.4.zip"));

                var source = new CancellationTokenSource(); source.Cancel();
                Throws<OperationCanceledException>(delegate
                {
                    UpdatePackageValidator.ValidateAndExtract(zip, Path.Combine(root, "cancelled"), null, HashVerifier.ComputeSha256(zip), source.Token);
                }, "pre-cancelled package extraction continued");
                True(!Directory.Exists(Path.Combine(root, "cancelled")), "cancelled extraction created output");
                source.Dispose();
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestUpdateStageRetention()
        {
            var root = NewTemporaryRoot();
            try
            {
                SemVersion version; True(SemVersion.TryParse(AssemblyName.GetAssemblyName(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "../../../../dist/SSRename.dll")).Version.ToString(3), out version), "test SemVer failed");
                var packageHash = new string('b', 64);
                Equal(UpdatePackageService.CreateStageKey(version, packageHash), UpdatePackageService.CreateStageKey(version, packageHash));

                var pluginDll = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "dist", "SSRename.dll"));
                True(File.Exists(pluginDll), "Release build SSRename.dll was not available for stage-cache verification");
                var stage = Path.Combine(root, UpdatePackageService.CreateStageKey(version, packageHash)); Directory.CreateDirectory(stage);
                var stagedDll = Path.Combine(stage, "SSRename.dll"); File.Copy(pluginDll, stagedDll);
                File.WriteAllText(Path.Combine(stage, "SSRename.dll.sha256"), HashVerifier.ComputeSha256(stagedDll));
                True(UpdatePackageService.IsReusableStage(stage, version), "valid staged DLL was not reusable");
                File.AppendAllText(stagedDll, "tamper");
                True(!UpdatePackageService.IsReusableStage(stage, version), "tampered staged DLL was reusable");

                var now = DateTime.UtcNow;
                var keep = "1.0.4-aaaaaaaaaaaa";
                foreach (var name in new[] { keep, "1.0.2-bbbbbbbbbbbb", "1.0.1-cccccccccccc", "0.9.9-dddddddddddd" })
                {
                    var path = Path.Combine(root, name); Directory.CreateDirectory(path); File.WriteAllText(Path.Combine(path, "marker"), "x");
                    Directory.SetLastWriteTimeUtc(path, now.AddHours(-Array.IndexOf(new[] { keep, "1.0.2-bbbbbbbbbbbb", "1.0.1-cccccccccccc", "0.9.9-dddddddddddd" }, name)));
                }
                var expired = Path.Combine(root, "0.1.0-eeeeeeeeeeee"); Directory.CreateDirectory(expired); Directory.SetLastWriteTimeUtc(expired, now.AddDays(-15));
                var unrelated = Path.Combine(root, "user-data"); Directory.CreateDirectory(unrelated);
                var staleAttempt = Path.Combine(root, ".staging-old"); Directory.CreateDirectory(staleAttempt); Directory.SetCreationTimeUtc(staleAttempt, now.AddDays(-2));

                UpdatePackageService.CleanupStagingDirectories(root, keep, now);
                Equal(UpdatePackageService.MaximumRetainedStages, Directory.GetDirectories(root).Length - (Directory.Exists(unrelated) ? 1 : 0));
                True(Directory.Exists(Path.Combine(root, keep)), "current cache entry was pruned");
                True(!Directory.Exists(expired), "expired stage was retained");
                True(!Directory.Exists(staleAttempt), "stale incomplete stage was retained");
                True(Directory.Exists(unrelated), "unrecognized user data directory was touched");
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestUpdaterRollback()
        {
            var root = Path.Combine(Path.GetTempPath(), "SSRename-updater-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var target = Path.Combine(root, "SSRename.dll");
                var sourceRoot = Path.Combine(root, "stage"); Directory.CreateDirectory(sourceRoot);
                var source = Path.Combine(sourceRoot, "SSRename.dll");
                File.WriteAllText(target, "original"); File.WriteAllText(source, "replacement");
                var hash = HashVerifier.ComputeSha256(source);
                SSRename.Updater.Program.ReplaceWithBackup(source, target, hash, "1.0.4");
                Equal("replacement", File.ReadAllText(target));
                True(Directory.GetFiles(root, "SSRename.dll.backup-1.0.4-*").Length == 1, "successful update did not retain the backup");
                File.WriteAllText(target, "original-again");
                Throws<IOException>(delegate
                {
                    SSRename.Updater.Program.ReplaceWithBackup(source, target, hash, "1.0.4", delegate(string incoming, string destination)
                    {
                        File.WriteAllText(destination, "partial-corruption");
                        throw new IOException("simulated replace failure");
                    });
                }, "simulated replacement failure was ignored");
                Equal("original-again", File.ReadAllText(target));
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        private static void TestBuiltReleasePackage()
        {
            var root = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", ".."));
            var pluginDll = Path.Combine(root, "dist", "SSRename.dll");
            var pluginVersion = AssemblyName.GetAssemblyName(pluginDll).Version;
            var versionText = pluginVersion.Major + "." + pluginVersion.Minor + "." + pluginVersion.Build;
            var packageName = "SSRename-" + versionText + ".zip";
            var zip = Path.Combine(root, "release", packageName);
            if (!File.Exists(zip)) return;

            var manifest = File.ReadAllText(Path.Combine(root, "release", "SHA256SUMS.txt"));
            var expectedHash = UpdatePackageService.GetRequiredPackageHash(manifest, packageName);
            True(HashVerifier.VerifySha256(zip, expectedHash), "local release ZIP did not match its SHA-256 manifest");
            var extract = Path.Combine(NewTemporaryRoot(), "validated-release");
            try
            {
                SemVersion expectedVersion; True(SemVersion.TryParse(versionText, out expectedVersion), "local release version was invalid");
                UpdatePackageValidator.ValidateAndExtract(zip, extract, expectedVersion, expectedHash, CancellationToken.None);
                var updater = Path.Combine(extract, "SSRename.Updater.exe");
                True(File.Exists(updater), "release ZIP did not contain the post-exit updater");
                var updaterName = AssemblyName.GetAssemblyName(updater);
                Equal("SSRename.Updater", updaterName.Name);
                Equal(versionText, updaterName.Version.Major + "." + updaterName.Version.Minor + "." + updaterName.Version.Build);
                var company = Assembly.ReflectionOnlyLoadFrom(updater).GetCustomAttributesData().FirstOrDefault(attribute => attribute.AttributeType.FullName == "System.Reflection.AssemblyCompanyAttribute");
                True(company != null && company.ConstructorArguments.Count == 1 && string.Equals(company.ConstructorArguments[0].Value as string, "Roxyz0501", StringComparison.Ordinal), "release updater company identity was invalid");
            }
            finally { var extractionRoot = Path.GetDirectoryName(extract); try { Directory.Delete(extractionRoot, true); } catch { } }
        }

        private static void CreateZip(string path, IEnumerable<string> entryNames)
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (var name in entryNames)
                {
                    var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                    using (var output = entry.Open()) output.WriteByte(0x41);
                }
            }
        }

        private static void Throws<T>(Action action, string message) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new InvalidOperationException(message);
        }

        private static void TestLegacyConfig()
        {
            var root = NewTemporaryRoot();
            try
            {
                var path = Path.Combine(root, "SSRename.config.xml");
                var first = PluginSettings.Load(path);
                True(first.LanguageWasMissing, "new Config was not marked for OS language detection");
                True(first.CheckUpdatesOnStartup, "update check default is not enabled");
                first.Language = Localization.Korean;
                first.Save(path);
                var second = PluginSettings.Load(path);
                True(!second.LanguageWasMissing, "saved language was treated as missing");
                Equal(Localization.Korean, second.Language);
                File.WriteAllText(path, "<?xml version=\"1.0\"?><PluginSettings><RenameEnabled>true</RenameEnabled></PluginSettings>");
                var legacy = PluginSettings.Load(path);
                True(legacy.LanguageWasMissing, "legacy Config did not trigger one-time language detection");
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestSettingsCadence()
        {
            Equal(TimeSpan.FromSeconds(60), SettingsSaveCoordinator.DefaultInterval);
            var baseline = new PluginSettings { Language = Localization.English };
            var current = baseline.Clone();
            var writes = 0;
            using (var noOp = new SettingsSaveCoordinator(baseline, delegate { return current.Clone(); }, delegate { Interlocked.Increment(ref writes); }, TimeSpan.FromMilliseconds(100)))
            {
                noOp.Start();
                Thread.Sleep(250);
                Equal(0, writes);
            }
            using (var coordinator = new SettingsSaveCoordinator(baseline, delegate { return current.Clone(); }, delegate { Interlocked.Increment(ref writes); }, TimeSpan.FromMilliseconds(600)))
            {
                coordinator.Start();
                Thread.Sleep(100);
                current.FileNameTemplate = "edit-one";
                Thread.Sleep(70);
                current.FileNameTemplate = "edit-two";
                Thread.Sleep(150);
                Equal(0, writes);
                True(SpinWait.SpinUntil(delegate { return Volatile.Read(ref writes) == 1; }, 500), "first fixed cadence save did not happen");
                Equal("edit-two", current.FileNameTemplate);
                Thread.Sleep(300);
                Equal(1, writes);
            }
        }

        private static void TestSettingsFinalFlush()
        {
            var root = NewTemporaryRoot();
            try
            {
                var path = Path.Combine(root, "config.xml");
                var baseline = new PluginSettings { Language = Localization.English };
                baseline.Save(path);
                var current = baseline.Clone();
                using (var coordinator = SettingsSaveCoordinator.ForFile(path, baseline, delegate { return current.Clone(); }, TimeSpan.FromSeconds(30)))
                {
                    coordinator.Start();
                    current.Language = Localization.Japanese;
                    True(coordinator.StopAndFlush(), "final save failed");
                }
                Equal(Localization.Japanese, PluginSettings.Load(path).Language);
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestSettingsFailureRetry()
        {
            var root = NewTemporaryRoot();
            try
            {
                var path = Path.Combine(root, "config.xml");
                var baseline = new PluginSettings { Language = Localization.English };
                baseline.Save(path);
                var original = File.ReadAllBytes(path);
                var current = baseline.Clone(); current.Language = Localization.Korean;
                var failed = 0;
                using (var coordinator = SettingsSaveCoordinator.ForFile(path, baseline, delegate { return current.Clone(); }, TimeSpan.FromMilliseconds(200)))
                {
                    coordinator.SaveFailed += delegate { Interlocked.Increment(ref failed); };
                    coordinator.Start();
                    using (var locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        True(SpinWait.SpinUntil(delegate { return Volatile.Read(ref failed) > 0; }, 1000), "locked save did not fail");
                        var afterFailure = File.ReadAllBytes(path);
                        True(BytesEqual(original, afterFailure), "failed save damaged existing config");
                    }
                    True(SpinWait.SpinUntil(delegate { return Localization.Korean == PluginSettings.Load(path).Language; }, 1500), "dirty save was not retried after failure");
                }
                True(failed > 0, "dirty save failure was not retained/retried");
                Equal(Localization.Korean, PluginSettings.Load(path).Language);
                Equal(0, Directory.GetFiles(root, "*.tmp").Length);
            }
            finally { Directory.Delete(root, true); }
        }

        private static void TestWatcherStop()
        {
            var root = NewTemporaryRoot();
            var sourceFolder = Path.Combine(root, "source"); var destination = Path.Combine(root, "destination"); Directory.CreateDirectory(sourceFolder);
            var entered = new ManualResetEvent(false); var release = new ManualResetEvent(false);
            try
            {
                using (var watcher = new ScreenshotWatcher(delegate(string path, TimeSpan timeout, CancellationToken token)
                {
                    entered.Set(); release.WaitOne(); return true;
                }))
                {
                    watcher.Restart(new PluginSettings { RenameEnabled = true, ScreenshotFolder = sourceFolder, UseScreenshotFolderAsDestination = false, DestinationFolder = destination, Language = Localization.English }, Context);
                    var original = Path.Combine(sourceFolder, "shot.png"); File.WriteAllBytes(original, new byte[] { 1, 2, 3 });
                    watcher.NotifyCreatedForTests(original);
                    True(entered.WaitOne(3000), "watch job did not start");
                    var stopping = System.Threading.Tasks.Task.Run((Action)watcher.Stop);
                    Thread.Sleep(100);
                    True(!stopping.IsCompleted, "Stop returned before in-flight processing completed");
                    release.Set();
                    True(stopping.Wait(3000), "Stop did not complete after job release");
                    True(File.Exists(original), "cancelled job moved the original image");
                    Equal(0, watcher.ActiveJobCount);
                }
            }
            finally { release.Set(); entered.Dispose(); release.Dispose(); Directory.Delete(root, true); }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            if (left.Length != right.Length) return false;
            for (var i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }

        private static ScreenshotContext Context()
        {
            return new ScreenshotContext
            {
                CharacterName = "Taro Yamada",
                WorldName = "Chocobo",
                PlaceName = "リムサ・ロミンサ：上甲板層",
                WeatherName = "快晴",
                EorzeaTime = "ET1842",
                CapturedAtUtc = DateTime.UtcNow
            };
        }

        private static string NewTemporaryRoot()
        {
            var root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test-temp", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return root;
        }

        private static void Run(string name, Action test)
        {
            try { test(); Console.WriteLine("PASS " + name); }
            catch (Exception ex) { failures++; Console.WriteLine("FAIL " + name + ": " + ex); }
        }

        private static void Equal<T>(T expected, T actual)
        {
            if (!object.Equals(expected, actual))
                throw new InvalidOperationException("expected [" + expected + "] but was [" + actual + "]");
        }

        private static void True(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
