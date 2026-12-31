using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GameDrop.App.Infrastructure;
using MonoTorrent;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Resolves direct HTTP/HTTPS download links and owns their transfers.
    /// Probing only reads headers (HEAD, or a one-byte ranged GET when HEAD is
    /// not supported), so nothing is written until the user starts the download.
    /// </summary>
    public sealed class DirectDownloadService : IDisposable
    {
        private const int ProbeTimeoutSeconds = 20;
        private const long SafetyMarginBytes = 512L * 1024 * 1024;

        private readonly IAppLogger _logger;
        private readonly HttpClient _client;
        private readonly object _gate = new object();
        private readonly List<DirectDownload> _active = new List<DirectDownload>();
        private bool _disposed;

        public DirectDownloadService(IAppLogger logger)
        {
            _logger = logger ?? NullAppLogger.Instance;
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.None,
                UseCookies = false
            };
            _client = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _client.DefaultRequestHeaders.UserAgent.ParseAdd("GameDrop/1.0");
        }

        /// <summary>
        /// Reads the file name and size for a direct link without downloading
        /// the body.
        /// </summary>
        public async Task<TorrentPreview> LoadPreviewAsync(
            string url,
            CancellationToken cancellationToken)
        {
            string normalized;
            if (!DownloadLinkHelper.TryNormalizeHttpUrl(url, out normalized))
            {
                throw new TorrentException(
                    "That download link is not valid. It should start with http:// or https://.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            _logger.Info("Downloads", "Reading direct download link " + normalized + ".");

            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(ProbeTimeoutSeconds)))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
            {
                HttpResponseMessage response;
                try
                {
                    response = await ProbeAsync(normalized, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    throw new TorrentException(
                        "The server did not answer within " + ProbeTimeoutSeconds
                        + " seconds. Check the link or try again.");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    throw new TorrentException(DescribeProbeError(exception), exception);
                }

                using (response)
                {
                    if ((int)response.StatusCode == 416)
                    {
                        throw new TorrentException(
                            "The server refused the download request (HTTP 416). Check the link and try again.");
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        var status = (int)response.StatusCode;
                        var reason = response.ReasonPhrase;
                        throw new TorrentException(
                            "The server answered HTTP " + status
                            + (string.IsNullOrWhiteSpace(reason) ? string.Empty : " (" + reason.Trim() + ")")
                            + ". Check that the link is still valid and public.");
                    }

                    var preview = BuildPreview(normalized, response);
                    _logger.Info(
                        "Downloads",
                        "Direct link resolved: '" + preview.Name + "' ("
                        + (preview.SizeKnown ? Formatters.Bytes(preview.Size) : "size unknown") + ").");
                    return preview;
                }
            }
        }

        /// <summary>
        /// Builds the preview for a saved direct download without contacting
        /// the server. The real size is read from the response headers when the
        /// transfer resumes; an already finished file is detected on disk.
        /// </summary>
        public static TorrentPreview BuildLocalPreview(string url, string fileName)
        {
            var name = string.IsNullOrWhiteSpace(fileName) ? "download" : fileName.Trim();
            return new TorrentPreview
            {
                IsDirect = true,
                SourceUrl = url,
                MagnetUri = url,
                Name = name,
                FileName = name,
                Size = 0,
                SizeKnown = false,
                InfoHash = null,
                Comment = null,
                Trackers = new List<string>(),
                Files = new List<TorrentPreviewFile>
                {
                    new TorrentPreviewFile
                    {
                        Path = name,
                        DisplayPath = name,
                        Name = name,
                        Directory = string.Empty,
                        Size = 0,
                        SizeKnown = false
                    }
                }
            };
        }

        private async Task<HttpResponseMessage> ProbeAsync(string url, CancellationToken token)
        {
            try
            {
                using (var head = new HttpRequestMessage(HttpMethod.Head, url))
                {
                    var headResponse = await _client
                        .SendAsync(head, HttpCompletionOption.ResponseHeadersRead, token)
                        .ConfigureAwait(false);
                    if (headResponse.IsSuccessStatusCode)
                    {
                        return headResponse;
                    }

                    // Some servers reject HEAD or do not send useful headers on
                    // it. Fall through to a one-byte ranged GET, which still
                    // only reads the response headers before being disposed.
                    headResponse.Dispose();
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // A server or proxy may drop HEAD requests. Try the GET probe.
            }

            using (var get = new HttpRequestMessage(HttpMethod.Get, url))
            {
                get.Headers.Range = new RangeHeaderValue(0, 0);
                return await _client
                    .SendAsync(get, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
            }
        }

        private static TorrentPreview BuildPreview(string url, HttpResponseMessage response)
        {
            var finalUri = response.RequestMessage != null && response.RequestMessage.RequestUri != null
                ? response.RequestMessage.RequestUri
                : new Uri(url);
            var fileName = ResolveFileName(response, finalUri);

            long size = 0;
            var sizeKnown = false;
            var contentRange = response.Content.Headers.ContentRange;
            if (contentRange != null)
            {
                if (contentRange.HasLength && contentRange.Length.HasValue && contentRange.Length.Value >= 0)
                {
                    size = contentRange.Length.Value;
                    sizeKnown = true;
                }
            }
            else
            {
                var contentLength = response.Content.Headers.ContentLength;
                if (contentLength.HasValue && contentLength.Value >= 0)
                {
                    size = contentLength.Value;
                    sizeKnown = true;
                }
            }

            var preview = new TorrentPreview
            {
                IsDirect = true,
                SourceUrl = url,
                MagnetUri = url,
                Name = fileName,
                FileName = fileName,
                Size = size,
                SizeKnown = sizeKnown,
                InfoHash = null,
                Comment = null,
                Trackers = new List<string>(),
                Files = new List<TorrentPreviewFile>
                {
                    new TorrentPreviewFile
                    {
                        Path = fileName,
                        DisplayPath = fileName,
                        Name = fileName,
                        Directory = string.Empty,
                        Size = size,
                        SizeKnown = sizeKnown
                    }
                }
            };
            return preview;
        }

        private static string ResolveFileName(HttpResponseMessage response, Uri finalUri)
        {
            string candidate = null;
            var disposition = response.Content.Headers.ContentDisposition;
            if (disposition != null)
            {
                candidate = StripQuotes(disposition.FileNameStar);
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    candidate = StripQuotes(disposition.FileName);
                }
            }

            if (string.IsNullOrWhiteSpace(candidate))
            {
                try
                {
                    var path = finalUri.IsAbsoluteUri ? finalUri.AbsolutePath : finalUri.OriginalString;
                    path = (path ?? string.Empty).TrimEnd('/');
                    var slash = path.LastIndexOf('/');
                    if (slash >= 0)
                    {
                        path = path.Substring(slash + 1);
                    }

                    candidate = Uri.UnescapeDataString(path);
                }
                catch
                {
                    candidate = null;
                }
            }

            var sanitized = SanitizeFileName(candidate);
            return string.IsNullOrWhiteSpace(sanitized) ? "download" : sanitized;
        }

        private static string StripQuotes(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            return value.Trim().Trim('"').Trim();
        }

        /// <summary>
        /// Removes characters Windows rejects and protects reserved device
        /// names so a hostile Content-Disposition header cannot escape the
        /// destination folder or fail to save.
        /// </summary>
        public static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var trimmed = name.Trim().Trim('"').Trim();
            var invalid = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(trimmed.Length);
            foreach (var character in trimmed)
            {
                builder.Append(character < 32 || Array.IndexOf(invalid, character) >= 0 ? '_' : character);
            }

            var cleaned = builder.ToString().Trim().TrimEnd('.', ' ');
            if (cleaned.Length == 0 || cleaned == "." || cleaned == "..")
            {
                return null;
            }

            var stem = cleaned;
            var dot = stem.IndexOf('.');
            if (dot >= 0)
            {
                stem = stem.Substring(0, dot);
            }

            if (IsReservedDeviceName(stem.TrimEnd(' ')))
            {
                cleaned = "_" + cleaned;
            }

            if (cleaned.Length > 180)
            {
                var extension = Path.GetExtension(cleaned);
                if (extension.Length > 20)
                {
                    extension = string.Empty;
                }

                var baseName = Path.GetFileNameWithoutExtension(cleaned);
                if (string.IsNullOrEmpty(baseName))
                {
                    baseName = cleaned;
                    extension = string.Empty;
                }

                var maxBase = Math.Max(1, 180 - extension.Length);
                if (baseName.Length > maxBase)
                {
                    baseName = baseName.Substring(0, maxBase);
                }

                cleaned = baseName + extension;
            }

            return cleaned;
        }

        private static bool IsReservedDeviceName(string stem)
        {
            if (string.IsNullOrEmpty(stem))
            {
                return false;
            }

            var upper = stem.ToUpperInvariant();
            if (upper == "CON" || upper == "PRN" || upper == "AUX" || upper == "NUL")
            {
                return true;
            }

            if (upper.Length == 4
                && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal))
                && upper[3] >= '1' && upper[3] <= '9')
            {
                return true;
            }

            return false;
        }

        private static bool IsFileNameTaken(string savePath, string candidate)
        {
            return File.Exists(Path.Combine(savePath, candidate))
                || Directory.Exists(Path.Combine(savePath, candidate))
                || File.Exists(Path.Combine(savePath, candidate + DirectDownload.PartSuffix));
        }

        private static string MakeUniqueFileName(string savePath, string fileName)
        {
            var candidate = fileName;
            if (!IsFileNameTaken(savePath, candidate))
            {
                return candidate;
            }

            var stem = Path.GetFileNameWithoutExtension(fileName);
            var extension = Path.GetExtension(fileName);
            for (var index = 1; index < 1000; index++)
            {
                candidate = stem + " (" + index + ")" + extension;
                if (!IsFileNameTaken(savePath, candidate))
                {
                    return candidate;
                }
            }

            return stem + " (" + Guid.NewGuid().ToString("N").Substring(0, 8) + ")" + extension;
        }

        public Task<DirectDownload> StartAsync(
            TorrentPreview preview,
            string savePath,
            string fileName,
            bool startPaused = false)
        {
            return StartAsync(preview, savePath, fileName, startPaused, false);
        }

        /// <summary>
        /// Creates the partial file handle for a direct download. Pass
        /// <paramref name="resumeExisting"/> when restoring a saved transfer so
        /// an already finished file is reported as complete and a paused one
        /// keeps its original file name.
        /// </summary>
        public Task<DirectDownload> StartAsync(
            TorrentPreview preview,
            string savePath,
            string fileName,
            bool startPaused,
            bool resumeExisting)
        {
            if (preview == null || !preview.IsDirect)
            {
                throw new ArgumentException("A direct download preview is required.", nameof(preview));
            }

            if (string.IsNullOrWhiteSpace(savePath))
            {
                throw new ArgumentException("A download folder is required.", nameof(savePath));
            }

            var url = preview.SourceUrl ?? preview.MagnetUri;
            string normalizedUrl;
            if (!DownloadLinkHelper.TryNormalizeHttpUrl(url, out normalizedUrl))
            {
                throw new TorrentException("That download link is not valid.");
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(DirectDownloadService));
                }
            }

            var resolvedName = SanitizeFileName(
                !string.IsNullOrWhiteSpace(fileName)
                    ? fileName
                    : (!string.IsNullOrWhiteSpace(preview.FileName) ? preview.FileName : preview.Name));
            if (string.IsNullOrWhiteSpace(resolvedName))
            {
                resolvedName = "download";
            }

            var fullSavePath = Path.GetFullPath(savePath);
            if (!resumeExisting)
            {
                resolvedName = MakeUniqueFileName(fullSavePath, resolvedName);
            }

            var finalPath = Path.Combine(fullSavePath, resolvedName);
            var partPath = finalPath + ".gamedrop.part";
            var effective = BuildEffectivePreview(preview, normalizedUrl, resolvedName);
            var download = new DirectDownload(
                _logger,
                _client,
                normalizedUrl,
                resolvedName,
                fullSavePath,
                effective,
                DateTimeOffset.Now);

            if (resumeExisting && File.Exists(finalPath))
            {
                download.MarkAlreadyComplete(new FileInfo(finalPath).Length);
                Register(download);
                return Task.FromResult(download);
            }

            if (effective.SizeKnown && effective.Size > 0)
            {
                EnsureSufficientFreeSpace(effective.Name, effective.Size, fullSavePath, partPath);
            }

            Directory.CreateDirectory(fullSavePath);
            Register(download);

            if (startPaused)
            {
                download.ParkPaused();
            }
            else
            {
                download.StartWorker();
            }

            _logger.Info(
                "Downloads",
                (startPaused ? "Added paused '" : "Started '") + resolvedName
                + "' from " + normalizedUrl + " into '" + fullSavePath + "'.");
            return Task.FromResult(download);
        }

        private static TorrentPreview BuildEffectivePreview(
            TorrentPreview preview,
            string normalizedUrl,
            string fileName)
        {
            var sizeKnown = preview.SizeKnown;
            var size = sizeKnown ? Math.Max(0, preview.Size) : 0;
            return new TorrentPreview
            {
                IsDirect = true,
                SourceUrl = normalizedUrl,
                MagnetUri = normalizedUrl,
                Name = fileName,
                FileName = fileName,
                Size = size,
                SizeKnown = sizeKnown,
                InfoHash = null,
                Comment = null,
                Trackers = new List<string>(),
                Files = new List<TorrentPreviewFile>
                {
                    new TorrentPreviewFile
                    {
                        Path = fileName,
                        DisplayPath = fileName,
                        Name = fileName,
                        Directory = string.Empty,
                        Size = size,
                        SizeKnown = sizeKnown
                    }
                }
            };
        }

        private void Register(DirectDownload download)
        {
            lock (_gate)
            {
                _active.Add(download);
            }
        }

        private void Unregister(DirectDownload download)
        {
            lock (_gate)
            {
                _active.Remove(download);
            }
        }

        public async Task PauseAsync(DirectDownload download)
        {
            if (download == null)
            {
                return;
            }

            await download.PauseAsync().ConfigureAwait(false);
            _logger.Info("Downloads", "Paused '" + download.Name + "'.");
        }

        public Task ResumeAsync(DirectDownload download)
        {
            if (download != null)
            {
                download.Resume();
                _logger.Info("Downloads", "Resumed '" + download.Name + "'.");
            }

            return Task.CompletedTask;
        }

        public async Task RemoveAsync(DirectDownload download)
        {
            if (download == null)
            {
                return;
            }

            await download.StopAsync().ConfigureAwait(false);
            Unregister(download);
            _logger.Info("Downloads", "Removed '" + download.Name + "' from the queue (partial files kept).");
        }

        private void EnsureSufficientFreeSpace(string name, long totalBytes, string savePath, string partPath)
        {
            long existingBytes = 0;
            try
            {
                var part = new FileInfo(partPath);
                if (part.Exists)
                {
                    existingBytes = Math.Min(part.Length, totalBytes);
                }
            }
            catch
            {
                // An uninspectable partial file just does not count as progress.
            }

            string root;
            long availableBytes;
            try
            {
                root = Path.GetPathRoot(savePath);
                if (string.IsNullOrWhiteSpace(root))
                {
                    return;
                }

                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                {
                    return;
                }

                availableBytes = drive.AvailableFreeSpace;
            }
            catch (Exception exception)
            {
                _logger.Warn(
                    "Downloads",
                    "The free space for '" + savePath + "' could not be checked.",
                    exception);
                return;
            }

            var remainingBytes = Math.Max(0, totalBytes - existingBytes);
            if (remainingBytes + SafetyMarginBytes <= availableBytes)
            {
                return;
            }

            var message = "Not enough free space in '" + root + "'. This download needs about "
                + Formatters.Bytes(totalBytes) + ", only "
                + Formatters.Bytes(availableBytes) + " is available"
                + (existingBytes > 0
                    ? " (about " + Formatters.Bytes(existingBytes) + " is already downloaded)"
                    : string.Empty)
                + ". Choose a folder on a drive with more free space.";
            _logger.Warn("Downloads", "Blocked '" + name + "': " + message);
            throw new TorrentException(message);
        }

        private static string DescribeProbeError(Exception exception)
        {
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

            return "The download link could not be reached. " + detail;
        }

        public void Dispose()
        {
            List<DirectDownload> copy;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                copy = _active.ToList();
                _active.Clear();
            }

            foreach (var download in copy)
            {
                try
                {
                    download.CancelForShutdown();
                }
                catch
                {
                    // Best effort during exit.
                }
            }

            foreach (var download in copy)
            {
                try
                {
                    Task.Run(() => download.StopAsync()).Wait(TimeSpan.FromSeconds(2));
                }
                catch
                {
                    // Best effort during exit.
                }
            }

            try
            {
                _client.Dispose();
            }
            catch (Exception exception)
            {
                _logger.Warn("Downloads", "The direct download client could not be disposed.", exception);
            }
        }
    }
}
