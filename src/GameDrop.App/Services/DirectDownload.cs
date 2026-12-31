using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using GameDrop.App.Infrastructure;
using MonoTorrent;

namespace GameDrop.App.Services
{
    /// <summary>
    /// One direct HTTP(S) file download. Bytes are written into a
    /// ".gamedrop.part" file next to the final destination and resumed with an
    /// HTTP Range request, so pausing or restarting never throws away what was
    /// already received. The partial and final files always stay on disk.
    /// </summary>
    public sealed class DirectDownload : IQueueDownload
    {
        internal const string PartSuffix = ".gamedrop.part";
        private const int BufferSize = 81920;
        private const int MaxAttempts = 4;

        private readonly IAppLogger _logger;
        private readonly HttpClient _client;
        private readonly object _gate = new object();
        private readonly object _rateGate = new object();

        private TorrentTransferState _state;
        private long _totalSize;
        private long _downloadedBytes;
        private string _error;
        private CancellationTokenSource _workerCts;
        private Task _workerTask;
        private DateTime _rateWindowStartUtc;
        private long _rateWindowBytes;
        private double _rate;

        internal DirectDownload(
            IAppLogger logger,
            HttpClient client,
            string url,
            string fileName,
            string savePath,
            TorrentPreview preview,
            DateTimeOffset addedAt)
        {
            _logger = logger ?? NullAppLogger.Instance;
            _client = client ?? throw new ArgumentNullException(nameof(client));
            MagnetUri = url;
            Name = fileName;
            FileName = fileName;
            SavePath = Path.GetFullPath(savePath);
            OutputFilePath = Path.Combine(SavePath, fileName);
            PartFilePath = OutputFilePath + PartSuffix;
            Preview = preview ?? throw new ArgumentNullException(nameof(preview));
            AddedAt = addedAt;
            _totalSize = preview.SizeKnown ? Math.Max(0, preview.Size) : 0;
            _state = TorrentTransferState.Starting;
        }

        public string MagnetUri { get; private set; }
        public string Name { get; private set; }
        public string FileName { get; private set; }
        public string InfoHash { get { return null; } }
        public string SavePath { get; private set; }
        public string Comment { get { return null; } }
        public long TotalSize
        {
            get { lock (_gate) { return _totalSize; } }
        }

        public long SelectedSize
        {
            get { lock (_gate) { return _totalSize; } }
        }

        public int FileCount { get { return 1; } }
        public int SelectedFileCount { get { return 1; } }
        public IList<string> SelectedPaths
        {
            get { return new List<string> { FileName }; }
        }

        public DateTimeOffset AddedAt { get; private set; }
        public IList<string> Trackers
        {
            get { return new List<string>(); }
        }

        public bool IsDirect { get { return true; } }
        public string OutputFilePath { get; private set; }
        public string PartFilePath { get; private set; }
        public TorrentPreview Preview { get; private set; }

        internal bool IsWorkerActive
        {
            get
            {
                lock (_gate)
                {
                    return _workerTask != null && !_workerTask.IsCompleted;
                }
            }
        }

        /// <summary>
        /// Leaves a freshly added download paused until the caller resumes it.
        /// </summary>
        internal void ParkPaused()
        {
            lock (_gate)
            {
                _state = TorrentTransferState.Paused;
                _downloadedBytes = SafeFileLength(PartFilePath);
                if (_totalSize > 0 && _downloadedBytes > _totalSize)
                {
                    _downloadedBytes = 0;
                }
            }
        }

        /// <summary>
        /// Marks a restored download whose final file already exists as complete
        /// without touching the network.
        /// </summary>
        internal void MarkAlreadyComplete(long length)
        {
            lock (_gate)
            {
                _totalSize = Math.Max(0, length);
                _downloadedBytes = Math.Max(0, length);
                _error = null;
                _state = TorrentTransferState.Completed;
            }

            UpdatePreviewSize(Math.Max(0, length));
        }

        internal void StartWorker()
        {
            lock (_gate)
            {
                if (_state == TorrentTransferState.Completed)
                {
                    return;
                }

                if (_workerTask != null && !_workerTask.IsCompleted)
                {
                    return;
                }

                var cts = new CancellationTokenSource();
                _workerCts = cts;
                _error = null;
                _state = TorrentTransferState.Starting;
                _downloadedBytes = SafeFileLength(PartFilePath);
                if (_totalSize > 0 && _downloadedBytes > _totalSize)
                {
                    _downloadedBytes = 0;
                }

                ResetRateWindow();
                _workerTask = Task.Run(() => RunWorkerAsync(cts));
            }
        }

        internal async Task PauseAsync()
        {
            CancellationTokenSource cts;
            Task worker;
            lock (_gate)
            {
                if (_state == TorrentTransferState.Completed
                    || _state == TorrentTransferState.Failed
                    || _state == TorrentTransferState.Paused
                    || _state == TorrentTransferState.Stopped)
                {
                    return;
                }

                cts = _workerCts;
                worker = _workerTask;
                _workerCts = null;
            }

            if (cts != null)
            {
                try
                {
                    cts.Cancel();
                }
                catch
                {
                    // The worker may have finished between the check and cancel.
                }
            }

            if (worker != null)
            {
                try
                {
                    await worker.ConfigureAwait(false);
                }
                catch
                {
                    // The worker records its own errors.
                }
            }

            lock (_gate)
            {
                // If the transfer finished or failed while pausing, that final
                // state wins; otherwise report it as paused.
                if (_state == TorrentTransferState.Starting
                    || _state == TorrentTransferState.Downloading
                    || _state == TorrentTransferState.Verifying)
                {
                    _state = TorrentTransferState.Paused;
                    var length = SafeFileLength(PartFilePath);
                    if (length > 0 || _downloadedBytes == 0)
                    {
                        _downloadedBytes = length;
                    }
                }
            }
        }

        internal void Resume()
        {
            StartWorker();
        }

        internal async Task StopAsync()
        {
            CancellationTokenSource cts;
            Task worker;
            lock (_gate)
            {
                cts = _workerCts;
                worker = _workerTask;
                _workerCts = null;
            }

            if (cts != null)
            {
                try
                {
                    cts.Cancel();
                }
                catch
                {
                    // Already finished.
                }
            }

            if (worker != null)
            {
                try
                {
                    await worker.ConfigureAwait(false);
                }
                catch
                {
                    // The worker records its own errors.
                }
            }

            lock (_gate)
            {
                if (_state != TorrentTransferState.Completed && _state != TorrentTransferState.Failed)
                {
                    _state = TorrentTransferState.Stopped;
                }
            }
        }

        /// <summary>
        /// Cancels the worker during application exit. The partial file stays
        /// on disk and is resumed on the next launch.
        /// </summary>
        internal void CancelForShutdown()
        {
            CancellationTokenSource cts;
            lock (_gate)
            {
                cts = _workerCts;
            }

            if (cts != null)
            {
                try
                {
                    cts.Cancel();
                }
                catch
                {
                    // Best effort during exit.
                }
            }
        }

        private async Task RunWorkerAsync(CancellationTokenSource cts)
        {
            var token = cts.Token;
            try
            {
                await DownloadCoreAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Pause, removal or shutdown asked for this stop. The caller
                // owns the resulting state.
            }
            catch (Exception exception)
            {
                lock (_gate)
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    _error = DescribeError(exception);
                    _state = TorrentTransferState.Failed;
                }

                _logger.Warn("Downloads", "Direct download '" + Name + "' failed: " + _error, exception);
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_workerCts, cts))
                    {
                        _workerCts = null;
                    }
                }

                cts.Dispose();
            }
        }

        private async Task DownloadCoreAsync(CancellationToken token)
        {
            var attempts = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var completed = await DownloadAttemptAsync(token).ConfigureAwait(false);
                if (completed)
                {
                    break;
                }

                attempts++;
                if (attempts >= MaxAttempts)
                {
                    throw new IOException("The connection closed before the whole file arrived.");
                }

                await Task.Delay(400, token).ConfigureAwait(false);
            }

            CompleteFile();
        }

        private async Task<bool> DownloadAttemptAsync(CancellationToken token)
        {
            var restart = false;
            for (var rangeTry = 0; rangeTry < 2; rangeTry++)
            {
                token.ThrowIfCancellationRequested();
                var existing = restart ? 0 : SafeFileLength(PartFilePath);
                if (restart)
                {
                    TryDelete(PartFilePath);
                }

                using (var request = new HttpRequestMessage(HttpMethod.Get, MagnetUri))
                {
                    if (existing > 0)
                    {
                        request.Headers.Range = new RangeHeaderValue(existing, null);
                    }

                    using (var response = await _client
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                        .ConfigureAwait(false))
                    {
                        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                            && existing > 0
                            && rangeTry == 0)
                        {
                            // The partial file no longer matches the remote
                            // file. Start over once from zero.
                            restart = true;
                            continue;
                        }

                        if (!response.IsSuccessStatusCode)
                        {
                            var status = (int)response.StatusCode;
                            var reason = response.ReasonPhrase;
                            throw new TorrentException(
                                "The server returned HTTP " + status
                                + (string.IsNullOrWhiteSpace(reason) ? string.Empty : " (" + reason.Trim() + ")")
                                + " for this link.");
                        }

                        var partial = response.StatusCode == HttpStatusCode.PartialContent;
                        var headerTotal = ResolveTotal(response, existing, partial);
                        var append = false;
                        if (existing > 0)
                        {
                            var contentRange = response.Content.Headers.ContentRange;
                            append = partial
                                && contentRange != null
                                && contentRange.HasRange
                                && contentRange.From == existing;
                            if (!append)
                            {
                                // The server ignored the range or answered from a
                                // different offset; write the file from scratch.
                                existing = 0;
                                TryDelete(PartFilePath);
                            }
                        }

                        long knownTotal;
                        lock (_gate)
                        {
                            if (headerTotal > 0)
                            {
                                _totalSize = headerTotal;
                            }

                            knownTotal = _totalSize;
                        }

                        if (headerTotal > 0)
                        {
                            UpdatePreviewSize(headerTotal);
                        }

                        if (knownTotal > 0 && existing > knownTotal)
                        {
                            existing = 0;
                            append = false;
                            TryDelete(PartFilePath);
                        }

                        lock (_gate)
                        {
                            _downloadedBytes = existing;
                            if (_state == TorrentTransferState.Starting)
                            {
                                _state = TorrentTransferState.Downloading;
                            }
                        }

                        if (knownTotal > 0 && existing >= knownTotal)
                        {
                            return true;
                        }

                        long writtenThisAttempt = 0L;
                        try
                        {
                            using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (var file = new FileStream(
                                PartFilePath,
                                append ? FileMode.Append : FileMode.Create,
                                FileAccess.Write,
                                FileShare.Read,
                                BufferSize,
                                useAsync: true))
                            {
                                var buffer = new byte[BufferSize];
                                while (true)
                                {
                                    var read = await stream
                                        .ReadAsync(buffer, 0, buffer.Length, token)
                                        .ConfigureAwait(false);
                                    if (read <= 0)
                                    {
                                        break;
                                    }

                                    await file
                                        .WriteAsync(buffer, 0, read, token)
                                        .ConfigureAwait(false);
                                    writtenThisAttempt += read;
                                    lock (_gate)
                                    {
                                        _downloadedBytes = existing + writtenThisAttempt;
                                    }
                                }

                                await file.FlushAsync(token).ConfigureAwait(false);
                            }
                        }
                        catch (Exception exception) when (IsTransientTransferFailure(exception))
                        {
                            // The connection dropped (or the server closed the
                            // body early) after some bytes arrived. Keep what
                            // was written and let the caller issue a Range
                            // request from the new length. A real cancellation
                            // still propagates as OperationCanceledException.
                            token.ThrowIfCancellationRequested();
                            var interruptedLength = SafeFileLength(PartFilePath);
                            lock (_gate)
                            {
                                _downloadedBytes = interruptedLength > 0
                                    ? interruptedLength
                                    : Math.Max(existing, existing + writtenThisAttempt);
                            }

                            _logger.Warn(
                                "Downloads",
                                "Direct download '" + Name + "' was interrupted at "
                                + Formatters.Bytes(_downloadedBytes) + " and will resume.",
                                exception);
                            return false;
                        }

                        var finalLength = SafeFileLength(PartFilePath);
                        lock (_gate)
                        {
                            _downloadedBytes = finalLength;
                        }

                        if (knownTotal > 0)
                        {
                            return finalLength >= knownTotal;
                        }

                        // Unknown length: end of stream means the file is done.
                        return true;
                    }
                }
            }

            return false;
        }

        private static long ResolveTotal(HttpResponseMessage response, long existing, bool partial)
        {
            var contentRange = response.Content.Headers.ContentRange;
            if (contentRange != null)
            {
                if (contentRange.HasLength
                    && contentRange.Length.HasValue
                    && contentRange.Length.Value >= 0)
                {
                    return Math.Max(0, contentRange.Length.Value);
                }

                // Some servers send "bytes X-Y/" without the complete length.
                // Content-Length then covers only this range, so add its start.
                var rangeLength = response.Content.Headers.ContentLength;
                if (rangeLength.HasValue && rangeLength.Value >= 0)
                {
                    var start = contentRange.HasRange && contentRange.From.HasValue
                        ? Math.Max(0, contentRange.From.Value)
                        : 0;
                    return start + rangeLength.Value;
                }

                return 0;
            }

            var contentLength = response.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value >= 0)
            {
                return partial ? existing + contentLength.Value : contentLength.Value;
            }

            return 0;
        }

        private void CompleteFile()
        {
            var finalPath = OutputFilePath;
            var partPath = PartFilePath;
            try
            {
                if (File.Exists(finalPath))
                {
                    File.Delete(finalPath);
                }

                File.Move(partPath, finalPath);
            }
            catch (Exception exception)
            {
                throw new IOException(
                    "The finished file could not be moved to '" + finalPath + "'. " + exception.Message,
                    exception);
            }

            var length = SafeFileLength(finalPath);
            lock (_gate)
            {
                _totalSize = length;
                _downloadedBytes = length;
                _error = null;
                _state = TorrentTransferState.Completed;
            }

            UpdatePreviewSize(length);
            _logger.Info(
                "Downloads",
                "Direct download '" + Name + "' completed in '" + SavePath + "' ("
                + Formatters.Bytes(length) + ").");
        }

        private void UpdatePreviewSize(long total)
        {
            if (total <= 0 || Preview == null)
            {
                return;
            }

            Preview.Size = total;
            Preview.SizeKnown = true;
            if (Preview.Files != null && Preview.Files.Count > 0)
            {
                Preview.Files[0].Size = total;
                Preview.Files[0].SizeKnown = true;
            }
        }

        public TorrentStats GetStats()
        {
            TorrentTransferState state;
            long downloaded;
            long total;
            string error;
            lock (_gate)
            {
                state = _state;
                downloaded = _downloadedBytes;
                total = _totalSize;
                error = _error;
            }

            var completed = state == TorrentTransferState.Completed;
            if (completed)
            {
                downloaded = total > 0 ? total : downloaded;
            }

            double progress;
            if (completed)
            {
                progress = 100d;
            }
            else if (total > 0)
            {
                progress = Math.Max(0d, Math.Min(99.99d, downloaded * 100d / total));
            }
            else
            {
                progress = 0d;
            }

            var idle = state == TorrentTransferState.Paused
                || state == TorrentTransferState.Stopped
                || state == TorrentTransferState.Failed
                || state == TorrentTransferState.Completed;
            var rate = SampleRate(downloaded, idle);

            var stats = new TorrentStats
            {
                State = state,
                Progress = progress,
                DownloadRate = rate,
                UploadRate = 0,
                DownloadedBytes = Math.Max(0, downloaded),
                UploadedBytes = 0,
                Peers = 0,
                Seeds = 0,
                Leeches = 0,
                Connections = 0,
                UploadingTo = 0,
                IsComplete = completed,
                Error = error
            };
            stats.Files.Add(new TorrentFileProgress
            {
                Path = FileName,
                Length = total,
                Progress = progress,
                Included = true
            });
            return stats;
        }

        private long SampleRate(long downloaded, bool idle)
        {
            lock (_rateGate)
            {
                if (idle)
                {
                    _rateWindowStartUtc = default(DateTime);
                    _rateWindowBytes = 0;
                    _rate = 0;
                    return 0;
                }

                var now = DateTime.UtcNow;
                if (_rateWindowStartUtc == default(DateTime))
                {
                    _rateWindowStartUtc = now;
                    _rateWindowBytes = downloaded;
                    _rate = 0;
                    return 0;
                }

                var elapsed = (now - _rateWindowStartUtc).TotalSeconds;
                if (elapsed < 0.25)
                {
                    return Math.Max(0, (long)Math.Round(_rate));
                }

                var delta = downloaded - _rateWindowBytes;
                if (delta < 0)
                {
                    delta = 0;
                }

                var instant = delta / elapsed;
                if (_rate <= 0)
                {
                    _rate = instant;
                }
                else
                {
                    // Smooth over a few seconds so the ETA does not jump on
                    // every socket read.
                    var alpha = Math.Min(1d, elapsed / 3d);
                    _rate += alpha * (instant - _rate);
                }

                _rateWindowStartUtc = now;
                _rateWindowBytes = downloaded;
                return Math.Max(0, (long)Math.Round(_rate));
            }
        }

        private void ResetRateWindow()
        {
            lock (_rateGate)
            {
                _rateWindowStartUtc = default(DateTime);
                _rateWindowBytes = 0;
                _rate = 0;
            }
        }

        private static long SafeFileLength(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? Math.Max(0, info.Length) : 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// Network-side failures that happen while reading a response body.
        /// Anything unrelated to the body stream is not retried. When the
        /// caller cancelled, OperationCanceledException is thrown from the
        /// catch handler before this matters.
        /// </summary>
        private static bool IsTransientTransferFailure(Exception exception)
        {
            if (exception == null)
            {
                return false;
            }

            if (exception is OperationCanceledException)
            {
                return false;
            }

            if (exception is IOException
                || exception is HttpRequestException
                || exception is SocketException)
            {
                return true;
            }

            return exception.InnerException != null && IsTransientTransferFailure(exception.InnerException);
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // The FileStream below will surface a real error if the file
                // still cannot be written.
            }
        }

        private static string DescribeError(Exception exception)
        {
            if (exception is TorrentException)
            {
                return exception.Message;
            }

            var detail = exception.Message ?? "Unknown error.";
            var inner = exception.InnerException;
            while (inner != null)
            {
                if (!string.IsNullOrWhiteSpace(inner.Message)
                    && detail.IndexOf(inner.Message, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    detail = detail.TrimEnd('.') + ". " + inner.Message.Trim();
                }

                inner = inner.InnerException;
            }

            return "The download failed: " + detail;
        }
    }
}
