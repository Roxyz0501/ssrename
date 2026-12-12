using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace SSRename
{
    internal sealed class ScreenshotWatcher : IDisposable
    {
        private sealed class WorkItem
        {
            public string SourcePath;
            public long Generation;
            public PluginSettings Settings;
            public ScreenshotContext Context;
            public CancellationTokenSource Cancellation;
        }

        private static readonly HashSet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".png", ".jpg", ".jpeg", ".bmp" };
        private const int MaximumConcurrentJobs = 4;
        private const int MaximumPendingJobs = 256;
        private readonly object sync = new object();
        private readonly object lifecycleSync = new object();
        private readonly HashSet<string> processing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<WorkItem> pending = new Queue<WorkItem>();
        private readonly Func<string, TimeSpan, CancellationToken, bool> readyWaiter;
        private FileSystemWatcher watcher;
        private PluginSettings settings;
        private Func<ScreenshotContext> contextProvider;
        private CancellationTokenSource generationCancellation;
        private long generation;
        private int activeJobs;
        private bool accepting;
        private bool disposed;

        public event Action<string, bool> StatusChanged;
        public event Action<string, string> FileRenamed;

        public ScreenshotWatcher()
            : this(WaitUntilReady)
        {
        }

        internal ScreenshotWatcher(Func<string, TimeSpan, CancellationToken, bool> readyWaiter)
        {
            this.readyWaiter = readyWaiter ?? throw new ArgumentNullException("readyWaiter");
        }

        internal int ActiveJobCount
        {
            get { lock (sync) return activeJobs; }
        }

        internal void NotifyCreatedForTests(string sourcePath)
        {
            FileSystemWatcher active;
            lock (sync) active = watcher;
            if (active != null)
                OnCreated(active, new FileSystemEventArgs(WatcherChangeTypes.Created, Path.GetDirectoryName(sourcePath), Path.GetFileName(sourcePath)));
        }

        public void Restart(PluginSettings newSettings, Func<ScreenshotContext> newContextProvider)
        {
            if (newSettings == null) throw new ArgumentNullException("newSettings");
            lock (lifecycleSync)
            {
                if (disposed) throw new ObjectDisposedException("ScreenshotWatcher");
                StopCore();

                long currentGeneration;
                PluginSettings snapshot = newSettings.Clone();
                lock (sync)
                {
                    currentGeneration = ++generation;
                    settings = snapshot;
                    contextProvider = newContextProvider;
                    generationCancellation = new CancellationTokenSource();
                }

                if (!snapshot.RenameEnabled)
                {
                    Report(currentGeneration, lang => Localization.T(lang, "watch_paused"), false, false);
                    return;
                }
                if (string.IsNullOrWhiteSpace(snapshot.ScreenshotFolder) || !Directory.Exists(snapshot.ScreenshotFolder))
                {
                    Report(currentGeneration, lang => Localization.T(lang, "watch_folder_missing"), true, false);
                    return;
                }
                if (string.IsNullOrWhiteSpace(snapshot.EffectiveDestinationFolder))
                {
                    Report(currentGeneration, lang => Localization.T(lang, "destination_required"), true, false);
                    return;
                }

                FileSystemWatcher created = null;
                try
                {
                    Directory.CreateDirectory(snapshot.EffectiveDestinationFolder);
                    created = new FileSystemWatcher(snapshot.ScreenshotFolder)
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName
                    };
                    created.Created += OnCreated;
                    created.Error += OnWatcherError;
                    lock (sync)
                    {
                        if (currentGeneration != generation) return;
                        watcher = created;
                        accepting = true;
                    }
                    created.EnableRaisingEvents = true;
                    Report(currentGeneration, lang => Localization.T(lang, "watching", snapshot.ScreenshotFolder), false, true);
                }
                catch (Exception ex)
                {
                    if (created != null)
                    {
                        created.EnableRaisingEvents = false;
                        created.Created -= OnCreated;
                        created.Error -= OnWatcherError;
                        created.Dispose();
                    }
                    StopCore();
                    Report(currentGeneration, lang => Localization.T(lang, "watch_start_failed", ex.GetBaseException().Message), true, false);
                }
            }
        }

        public void UpdateSettings(PluginSettings newSettings)
        {
            if (newSettings == null) throw new ArgumentNullException("newSettings");
            lock (sync)
            {
                if (disposed || settings == null) return;
                settings = newSettings.Clone();
            }
        }

        public void Stop()
        {
            lock (lifecycleSync)
                StopCore();
        }

        private void StopCore()
        {
            FileSystemWatcher oldWatcher;
            CancellationTokenSource oldCancellation;
            lock (sync)
            {
                accepting = false;
                pending.Clear();
                oldWatcher = watcher;
                watcher = null;
                oldCancellation = generationCancellation;
                if (oldCancellation != null)
                    oldCancellation.Cancel();
            }

            if (oldWatcher != null)
            {
                oldWatcher.EnableRaisingEvents = false;
                oldWatcher.Created -= OnCreated;
                oldWatcher.Error -= OnWatcherError;
                oldWatcher.Dispose();
            }

            lock (sync)
            {
                while (activeJobs > 0)
                    Monitor.Wait(sync);
                if (ReferenceEquals(generationCancellation, oldCancellation))
                {
                    generationCancellation = null;
                    settings = null;
                    contextProvider = null;
                    processing.Clear();
                }
            }
            if (oldCancellation != null)
                oldCancellation.Dispose();
        }

        private void OnCreated(object sender, FileSystemEventArgs e)
        {
            if (!Extensions.Contains(Path.GetExtension(e.FullPath)))
                return;

            long currentGeneration;
            lock (sync)
            {
                if (disposed || !accepting || !ReferenceEquals(sender, watcher) || settings == null || !settings.RenameEnabled || generationCancellation == null)
                    return;
                currentGeneration = generation;
                if (!processing.Add(e.FullPath)) return;
                if (pending.Count < MaximumPendingJobs)
                {
                    // Settings are replaced, never mutated. The provider reads the latest
                    // published snapshot only; do not query ACT on a watcher thread.
                    var work = new WorkItem
                    {
                        SourcePath = e.FullPath,
                        Generation = generation,
                        Settings = settings,
                        Cancellation = generationCancellation
                    };
                    try { work.Context = contextProvider?.Invoke(); }
                    catch (Exception) { /* A missing snapshot leaves the original intact. */ }
                    if (activeJobs == MaximumConcurrentJobs)
                    {
                        pending.Enqueue(work);
                        return;
                    }
                    if (ThreadPool.QueueUserWorkItem(DrainQueue, work))
                    {
                        activeJobs++;
                        return;
                    }
                }
                processing.Remove(e.FullPath);
            }
            Report(currentGeneration, lang => Localization.T(lang, "watch_queue_full"), true, true);
        }

        private void DrainQueue(object state)
        {
            var work = (WorkItem)state;
            while (true)
            {
                ProcessFile(work);
                lock (sync)
                {
                    if (pending.Count == 0)
                    {
                        if (--activeJobs == 0) Monitor.PulseAll(sync);
                        return;
                    }
                    work = pending.Dequeue();
                }
            }
        }

        private void ProcessFile(WorkItem work)
        {
            bool released = false;
            try
            {
                var token = work.Cancellation.Token;
                token.ThrowIfCancellationRequested();
                bool ready;
                try { ready = readyWaiter(work.SourcePath, TimeSpan.FromSeconds(12), token); }
                catch (FileNotFoundException) { return; } // A late duplicate after a successful move.
                if (!ready)
                {
                    token.ThrowIfCancellationRequested();
                    throw new IOException(Localization.T(work.Settings.Language, "write_timeout"));
                }
                token.ThrowIfCancellationRequested();
                var context = work.Context;
                // Preserve the old opportunity to acquire a missing identity while the
                // file is being written, but never replace a valid capture-time identity.
                if (!HasIdentity(context)) context = contextProvider?.Invoke();
                if (!HasIdentity(context))
                    throw new InvalidOperationException(Localization.T(work.Settings.Language, "context_missing"));

                var fileName = FileNameService.BuildFileName(work.SourcePath, work.Settings.FileNameTemplate, context, work.Settings.Language);
                var destinationFolder = work.Settings.EffectiveDestinationFolder;
                if (string.IsNullOrWhiteSpace(destinationFolder))
                    throw new InvalidOperationException(Localization.T(work.Settings.Language, "destination_required"));
                // Do not hold the event/stop lock while looking for free suffixes.
                var destination = FileNameService.MoveToAvailablePath(destinationFolder, fileName,
                    work.SourcePath, work.Settings.Language, token, (source, target) =>
                {
                    lock (sync)
                    {
                        token.ThrowIfCancellationRequested();
                        File.Move(source, target);
                        // A new shot can reuse this path before observers return.
                        processing.Remove(work.SourcePath);
                        released = true;
                    }
                });

                if (!IsCurrentWork(work)) return;
                if (FileRenamed != null && destination != null)
                {
                    try { FileRenamed(work.SourcePath, destination); }
                    catch { /* UI observers must not turn a successful move into a reported processing failure. */ }
                }
                var completedName = Path.GetFileName(destination ?? work.SourcePath);
                Report(work.Generation, lang => Localization.T(lang, "rename_done", completedName), false, true);
            }
            catch (OperationCanceledException)
            {
                // A stopped generation leaves the original screenshot untouched.
            }
            catch (Exception ex)
            {
                if (!work.Cancellation.IsCancellationRequested)
                    Report(work.Generation, lang => Localization.T(lang, "rename_failed", Path.GetFileName(work.SourcePath), ex.GetBaseException().Message), true, true);
            }
            finally
            {
                if (!released)
                    lock (sync) processing.Remove(work.SourcePath);
            }
        }

        private static bool HasIdentity(ScreenshotContext context)
        {
            return context != null && !string.IsNullOrWhiteSpace(context.CharacterName) &&
                !string.IsNullOrWhiteSpace(context.WorldName);
        }

        private bool IsCurrentWork(WorkItem work)
        {
            lock (sync) return IsCurrentWorkLocked(work);
        }

        private bool IsCurrentWorkLocked(WorkItem work)
        {
            return accepting && !disposed && generation == work.Generation &&
                ReferenceEquals(generationCancellation, work.Cancellation) && !work.Cancellation.IsCancellationRequested;
        }

        private static bool WaitUntilReady(string path, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                        if (stream.Length > 0) return true;
                }
                catch (FileNotFoundException) { throw; }
                catch (DirectoryNotFoundException) { throw; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (cancellationToken.WaitHandle.WaitOne(150))
                    cancellationToken.ThrowIfCancellationRequested();
            }
            return false;
        }

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            long currentGeneration;
            lock (sync)
            {
                if (!accepting || disposed || !ReferenceEquals(sender, watcher) || settings == null) return;
                currentGeneration = generation;
            }
            Report(currentGeneration, lang => Localization.T(lang, "watch_error", e.GetException().Message), true, true);
        }

        private Func<string,string> lastStatus;
        private bool lastError;

        public void ReplayStatus()
        {
            lock (sync)
            {
                if (!disposed && lastStatus != null && settings != null)
                    StatusChanged?.Invoke(lastStatus(settings.Language), lastError);
            }
        }

        private void Report(long reportGeneration, Func<string,string> message, bool isError, bool requireAccepting)
        {
            Action<string, bool> handler;
            string localized;
            lock (sync)
            {
                if (disposed || reportGeneration != generation || (requireAccepting && !accepting)) return;
                lastStatus = message; lastError = isError;
                localized = message(settings?.Language);
                handler = StatusChanged;
            }
            if (handler != null)
            {
                try { handler(localized, isError); }
                catch { /* Watcher lifecycle is independent from UI subscriber failures. */ }
            }
        }

        public void Dispose()
        {
            lock (lifecycleSync)
            {
                if (disposed) return;
                StopCore();
                lock (sync) disposed = true;
            }
        }
    }
}
