using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace GameDrop.App.Services
{
    public sealed class RuntimeDependencyInstallOutcome
    {
        public bool Cancelled { get; set; }
        public bool Failed { get; set; }
        public string Error { get; set; }
        public string FailedLabel { get; set; }
    }

    /// <summary>
    /// Downloads official Microsoft runtime packages into a local cache,
    /// checks their Microsoft signature, and runs them silently with a hidden
    /// window. Every step reports state through the dependency status list.
    /// Test hooks on <see cref="DependencyRuntimeHooks"/> replace the network
    /// and installer process in offline tests.
    /// </summary>
    public sealed class RuntimeDependencyInstaller
    {
        private const int ProgressUpdateIntervalMs = 250;

        public static string ResolveCacheDirectory(InstallHelperRequest request)
        {
            try
            {
                if (request != null && !string.IsNullOrWhiteSpace(request.EngineCachePath))
                {
                    var engineCache = Path.GetFullPath(request.EngineCachePath.Trim());
                    var dataRoot = Path.GetDirectoryName(engineCache.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (!string.IsNullOrWhiteSpace(dataRoot))
                    {
                        return Path.Combine(dataRoot, "runtime-cache");
                    }
                }
            }
            catch (Exception)
            {
                // Fall through to the temporary folder.
            }

            return Path.Combine(Path.GetTempPath(), "GameDrop", "runtime-cache");
        }

        public RuntimeDependencyInstallOutcome Install(
            List<RuntimeDependencyStatus> dependencies,
            string cacheDirectory,
            Action onChanged,
            Func<bool> isCancelled,
            Action<string> log)
        {
            var outcome = new RuntimeDependencyInstallOutcome();
            if (dependencies == null || dependencies.Count == 0)
            {
                return outcome;
            }

            if (string.IsNullOrWhiteSpace(cacheDirectory))
            {
                cacheDirectory = Path.Combine(Path.GetTempPath(), "GameDrop", "runtime-cache");
            }

            var pending = dependencies.Where(item => item != null
                && string.Equals(item.State, RuntimeDependencyStates.Pending, StringComparison.OrdinalIgnoreCase)).ToList();
            if (pending.Count == 0)
            {
                return outcome;
            }

            try
            {
                Directory.CreateDirectory(cacheDirectory);
            }
            catch (Exception exception)
            {
                outcome.Failed = true;
                outcome.Error = "The runtime download folder could not be created: " + exception.Message;
                MarkRemaining(pending, null, "Not installed because the runtime cache folder is unavailable.");
                onChanged?.Invoke();
                return outcome;
            }

            foreach (var status in pending)
            {
                var package = RuntimeDependencyCatalog.Find(status.PackageId);
                if (package == null)
                {
                    status.State = RuntimeDependencyStates.Failed;
                    status.Message = "No official download is configured for this runtime.";
                    outcome.Failed = true;
                    outcome.Error = status.Label + ": no official download is configured.";
                    outcome.FailedLabel = status.Label;
                    onChanged?.Invoke();
                    break;
                }

                if (IsCancelled(isCancelled))
                {
                    status.State = RuntimeDependencyStates.Cancelled;
                    status.Message = "Cancelled before installation.";
                    outcome.Cancelled = true;
                    MarkRemaining(pending, status, "Cancelled.");
                    onChanged?.Invoke();
                    break;
                }

                log?.Invoke("Runtime " + status.Label + ": downloading " + package.Label + " (" + package.Url + ").");
                status.State = RuntimeDependencyStates.Downloading;
                status.Message = "Downloading " + package.Label + "…";
                status.ProgressPercent = null;
                onChanged?.Invoke();

                string downloaded;
                try
                {
                    downloaded = DownloadPackage(package, cacheDirectory, status, onChanged, isCancelled, log);
                }
                catch (OperationCanceledException)
                {
                    status.State = RuntimeDependencyStates.Cancelled;
                    status.Message = "Download cancelled.";
                    status.ProgressPercent = null;
                    outcome.Cancelled = true;
                    MarkRemaining(pending, status, "Cancelled.");
                    onChanged?.Invoke();
                    break;
                }
                catch (Exception exception)
                {
                    status.State = RuntimeDependencyStates.Failed;
                    status.Message = exception.Message;
                    status.ProgressPercent = null;
                    outcome.Failed = true;
                    outcome.Error = status.Label + ": " + exception.Message;
                    outcome.FailedLabel = status.Label;
                    log?.Invoke("Runtime " + status.Label + " failed during download: " + exception.Message);
                    MarkRemaining(pending, status, "Not installed because " + status.Label + " failed.");
                    onChanged?.Invoke();
                    break;
                }

                if (IsCancelled(isCancelled))
                {
                    status.State = RuntimeDependencyStates.Cancelled;
                    status.Message = "Cancelled before installation.";
                    status.ProgressPercent = null;
                    outcome.Cancelled = true;
                    MarkRemaining(pending, status, "Cancelled.");
                    onChanged?.Invoke();
                    break;
                }

                log?.Invoke("Runtime " + status.Label + ": installing " + package.Label + " from " + downloaded + ".");
                status.State = RuntimeDependencyStates.Installing;
                status.Message = "Installing " + package.Label + "…";
                status.ProgressPercent = null;
                onChanged?.Invoke();

                int exitCode;
                try
                {
                    exitCode = RunPackage(package, downloaded, cacheDirectory, isCancelled, log);
                }
                catch (OperationCanceledException)
                {
                    status.State = RuntimeDependencyStates.Cancelled;
                    status.Message = "Installation cancelled.";
                    status.ProgressPercent = null;
                    outcome.Cancelled = true;
                    MarkRemaining(pending, status, "Cancelled.");
                    onChanged?.Invoke();
                    break;
                }
                catch (Exception exception)
                {
                    status.State = RuntimeDependencyStates.Failed;
                    status.Message = exception.Message;
                    status.ProgressPercent = null;
                    outcome.Failed = true;
                    outcome.Error = status.Label + ": " + exception.Message;
                    outcome.FailedLabel = status.Label;
                    log?.Invoke("Runtime " + status.Label + " failed while installing: " + exception.Message);
                    MarkRemaining(pending, status, "Not installed because " + status.Label + " failed.");
                    onChanged?.Invoke();
                    break;
                }

                if (IsCancelled(isCancelled))
                {
                    status.State = RuntimeDependencyStates.Cancelled;
                    status.Message = "Installation cancelled.";
                    status.ProgressPercent = null;
                    outcome.Cancelled = true;
                    MarkRemaining(pending, status, "Cancelled.");
                    onChanged?.Invoke();
                    break;
                }

                if (IsSuccessExitCode(exitCode))
                {
                    status.State = RuntimeDependencyStates.Completed;
                    status.ProgressPercent = 100d;
                    status.Message = exitCode == 3010 || exitCode == 1641
                        ? "Installed. Restart Windows to finish."
                        : "Installed successfully.";
                    log?.Invoke("Runtime " + status.Label + " installed (exit code " + exitCode + ").");
                    onChanged?.Invoke();
                    continue;
                }

                status.State = RuntimeDependencyStates.Failed;
                status.Message = "The installer exited with code " + exitCode + ".";
                status.ProgressPercent = null;
                outcome.Failed = true;
                outcome.Error = status.Label + ": " + status.Message;
                outcome.FailedLabel = status.Label;
                log?.Invoke("Runtime " + status.Label + " installer failed with exit code " + exitCode + ".");
                MarkRemaining(pending, status, "Not installed because " + status.Label + " failed.");
                onChanged?.Invoke();
                break;
            }

            return outcome;
        }

        private static bool IsSuccessExitCode(int exitCode)
        {
            return exitCode == 0 || exitCode == 3010 || exitCode == 1641 || exitCode == 1638;
        }

        private static bool IsCancelled(Func<bool> isCancelled)
        {
            try
            {
                return isCancelled != null && isCancelled();
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void MarkRemaining(List<RuntimeDependencyStatus> pending, RuntimeDependencyStatus handled, string message)
        {
            foreach (var item in pending)
            {
                if (item == null || ReferenceEquals(item, handled))
                {
                    continue;
                }

                if (string.Equals(item.State, RuntimeDependencyStates.Pending, StringComparison.OrdinalIgnoreCase))
                {
                    item.State = RuntimeDependencyStates.Skipped;
                    item.Message = message;
                }
            }
        }

        private static string DownloadPackage(
            RuntimeDependencyPackage package,
            string cacheDirectory,
            RuntimeDependencyStatus status,
            Action onChanged,
            Func<bool> isCancelled,
            Action<string> log)
        {
            var destination = Path.Combine(cacheDirectory, package.FileName);
            if (File.Exists(destination) && VerifySignature(destination) == null)
            {
                log?.Invoke("Runtime " + package.Label + ": reusing cached download " + destination + ".");
                status.ProgressPercent = 100d;
                return destination;
            }

            var temporary = destination + ".part";
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch (Exception)
            {
                // A stale partial file is overwritten below.
            }

            using (var cancellation = new CancellationTokenSource())
            {
                var lastProgressMs = 0L;
                var clock = Stopwatch.StartNew();
                var progress = new SynchronousProgress<double>(value =>
                {
                    if (value >= 0d && value <= 100d)
                    {
                        status.ProgressPercent = value;
                    }

                    var now = clock.ElapsedMilliseconds;
                    if (now - lastProgressMs >= ProgressUpdateIntervalMs)
                    {
                        lastProgressMs = now;
                        onChanged?.Invoke();
                    }

                    if (IsCancelled(isCancelled))
                    {
                        try
                        {
                            cancellation.Cancel();
                        }
                        catch (Exception)
                        {
                            // Already disposed.
                        }
                    }
                });

                try
                {
                    var hook = DependencyRuntimeHooks.Download;
                    Task download;
                    if (hook != null)
                    {
                        download = hook(package, temporary, progress, cancellation.Token);
                        download.GetAwaiter().GetResult();
                    }
                    else
                    {
                        DownloadViaHttpAsync(package, temporary, progress, cancellation.Token).GetAwaiter().GetResult();
                    }
                }
                catch (OperationCanceledException)
                {
                    SafeDelete(temporary);
                    throw;
                }
                catch (AggregateException aggregate) when (aggregate.InnerException is OperationCanceledException)
                {
                    SafeDelete(temporary);
                    throw new OperationCanceledException();
                }
                catch (Exception exception)
                {
                    SafeDelete(temporary);
                    var inner = exception is AggregateException && ((AggregateException)exception).InnerException != null
                        ? ((AggregateException)exception).InnerException
                        : exception;
                    if (inner is OperationCanceledException)
                    {
                        throw new OperationCanceledException();
                    }

                    throw new InvalidOperationException("The download failed: " + inner.Message, inner);
                }

                if (IsCancelled(isCancelled))
                {
                    SafeDelete(temporary);
                    throw new OperationCanceledException();
                }

                if (!File.Exists(temporary) || new FileInfo(temporary).Length == 0)
                {
                    SafeDelete(temporary);
                    throw new InvalidOperationException("The downloaded file was empty.");
                }

                var signatureError = VerifySignature(temporary);
                if (signatureError != null)
                {
                    log?.Invoke("Runtime " + package.Label + ": signature verification failed: " + signatureError);
                    SafeDelete(temporary);
                    throw new InvalidOperationException("The downloaded runtime did not pass Microsoft signature verification.");
                }

                try
                {
                    if (File.Exists(destination))
                    {
                        File.Delete(destination);
                    }

                    File.Move(temporary, destination);
                }
                catch (Exception exception)
                {
                    SafeDelete(temporary);
                    throw new InvalidOperationException("The downloaded runtime could not be saved: " + exception.Message, exception);
                }
            }

            status.ProgressPercent = 100d;
            log?.Invoke("Runtime " + package.Label + ": downloaded and signature verified.");
            return destination;
        }

        private static async Task DownloadViaHttpAsync(
            RuntimeDependencyPackage package,
            string temporaryPath,
            IProgress<double> progress,
            CancellationToken cancellationToken)
        {
            using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
            {
                using (var response = await client.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    var total = response.Content.Headers.ContentLength ?? 0L;
                    using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var buffer = new byte[64 * 1024];
                        long done = 0;
                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var read = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
                            if (read <= 0)
                            {
                                break;
                            }

                            await output.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                            done += read;
                            if (total > 0 && progress != null)
                            {
                                progress.Report(Math.Min(100d, done * 100d / total));
                            }
                        }

                        output.Flush();
                        progress?.Report(100d);
                    }
                }
            }
        }

        /// <summary>
        /// Reports progress synchronously on the calling thread. The helper
        /// runs without a UI synchronization context, so the framework's
        /// Progress&lt;T&gt; would mutate the status from the thread pool and
        /// race the status file writes.
        /// </summary>
        private sealed class SynchronousProgress<T> : IProgress<T>
        {
            private readonly Action<T> _handler;

            public SynchronousProgress(Action<T> handler)
            {
                _handler = handler;
            }

            public void Report(T value)
            {
                _handler?.Invoke(value);
            }
        }

        public static string VerifySignature(string path)
        {
            var hook = DependencyRuntimeHooks.VerifySignature;
            if (hook != null)
            {
                try
                {
                    return hook(path);
                }
                catch (Exception exception)
                {
                    return exception.Message;
                }
            }

            try
            {
                var certificate = X509Certificate.CreateFromSignedFile(path);
                if (certificate == null)
                {
                    return "The file is not digitally signed.";
                }

                var certificate2 = new X509Certificate2(certificate);
                if (certificate2.Subject.IndexOf("Microsoft Corporation", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    return "The file is not signed by Microsoft Corporation.";
                }

                using (var chain = new X509Chain())
                {
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
                    if (!chain.Build(certificate2))
                    {
                        return "The Microsoft signature chain could not be verified.";
                    }
                }

                return null;
            }
            catch (Exception exception)
            {
                return "The file is not digitally signed: " + exception.Message;
            }
        }

        private static void SafeDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
                // Best effort cleanup.
            }
        }

        private int RunPackage(
            RuntimeDependencyPackage package,
            string downloadedFile,
            string cacheDirectory,
            Func<bool> isCancelled,
            Action<string> log)
        {
            var hook = DependencyRuntimeHooks.RunInstaller;
            if (hook != null)
            {
                return hook(package, downloadedFile, isCancelled);
            }

            if (package.IsDirectX)
            {
                var extractDirectory = Path.Combine(cacheDirectory, "directx-jun2010");
                try
                {
                    if (Directory.Exists(extractDirectory))
                    {
                        Directory.Delete(extractDirectory, true);
                    }
                }
                catch (Exception)
                {
                    // A fresh folder name is used below if the old one is locked.
                    extractDirectory = Path.Combine(cacheDirectory, "directx-jun2010-" + Guid.NewGuid().ToString("N").Substring(0, 6));
                }

                Directory.CreateDirectory(extractDirectory);
                log?.Invoke("Extracting the DirectX runtime package to " + extractDirectory + ".");
                var extractCode = RunProcess(downloadedFile, "/Q /T:\"" + extractDirectory + "\"", 600, isCancelled);
                if (extractCode != 0)
                {
                    return extractCode;
                }

                var setup = Path.Combine(extractDirectory, "DXSETUP.exe");
                if (!File.Exists(setup))
                {
                    throw new InvalidOperationException("The DirectX package did not contain DXSETUP.exe.");
                }

                return RunProcess(setup, "/silent", 900, isCancelled);
            }

            return RunProcess(downloadedFile, package.Arguments, 1800, isCancelled);
        }

        private static int RunProcess(string fileName, string arguments, int timeoutSeconds, Func<bool> isCancelled)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments ?? string.Empty,
                WorkingDirectory = Path.GetDirectoryName(fileName) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using (var process = Process.Start(startInfo))
            {
                if (process == null)
                {
                    throw new InvalidOperationException("The runtime installer did not start.");
                }

                var clock = Stopwatch.StartNew();
                while (true)
                {
                    if (process.WaitForExit(150))
                    {
                        process.WaitForExit(500);
                        return process.ExitCode;
                    }

                    if (IsCancelled(isCancelled))
                    {
                        try
                        {
                            InstallEngine.TaskKillTree(process.Id, 3000);
                        }
                        catch (Exception)
                        {
                            // Best effort.
                        }

                        throw new OperationCanceledException();
                    }

                    if (clock.Elapsed.TotalSeconds >= timeoutSeconds)
                    {
                        try
                        {
                            InstallEngine.TaskKillTree(process.Id, 3000);
                        }
                        catch (Exception)
                        {
                            // Best effort.
                        }

                        throw new InvalidOperationException("The runtime installer timed out.");
                    }
                }
            }
        }
    }
}
