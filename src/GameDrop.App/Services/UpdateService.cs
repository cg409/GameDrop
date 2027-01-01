using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GameDrop.App.Infrastructure;
using Newtonsoft.Json;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Outcome of one update check against the GitHub Releases feed.
    /// Never throws; failures are reported through <see cref="ErrorMessage"/>.
    /// </summary>
    public sealed class UpdateCheckResult
    {
        public bool Succeeded { get; set; }
        public bool IsUpdateAvailable { get; set; }
        public string CurrentVersion { get; set; }
        public string LatestVersion { get; set; }
        public string TagName { get; set; }
        public string ReleaseName { get; set; }
        public string ReleaseNotes { get; set; }
        public string ReleaseUrl { get; set; }
        public string DownloadUrl { get; set; }
        public string DownloadName { get; set; }

        /// <summary>Asset size reported by GitHub, or 0 when unknown.</summary>
        public long DownloadSize { get; set; }

        /// <summary>
        /// Lowercase hex SHA-256 from the asset's GitHub digest field, or null
        /// when the release asset has no digest.
        /// </summary>
        public string DownloadSha256 { get; set; }

        /// <summary>
        /// True when the chosen asset is a portable ZIP served over HTTPS that
        /// GameDrop can download, verify and apply itself.
        /// </summary>
        public bool CanInstallUpdate { get; set; }

        public string ErrorMessage { get; set; }
        public DateTimeOffset CheckedAt { get; set; }
    }

    internal sealed class GitHubRelease
    {
        [JsonProperty("tag_name")]
        public string TagName { get; set; }

        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("html_url")]
        public string HtmlUrl { get; set; }

        [JsonProperty("body")]
        public string Body { get; set; }

        [JsonProperty("draft")]
        public bool Draft { get; set; }

        [JsonProperty("prerelease")]
        public bool Prerelease { get; set; }

        [JsonProperty("assets")]
        public List<GitHubReleaseAsset> Assets { get; set; }
    }

    internal sealed class GitHubReleaseAsset
    {
        [JsonProperty("name")]
        public string Name { get; set; }

        [JsonProperty("size")]
        public long Size { get; set; }

        [JsonProperty("digest")]
        public string Digest { get; set; }

        [JsonProperty("browser_download_url")]
        public string BrowserDownloadUrl { get; set; }
    }

    /// <summary>
    /// Serverless update notifier. Reads the latest published GitHub release
    /// from the public GitHub REST API (no backend of our own) and compares
    /// its tag with the running assembly version. The feed is the repository
    /// set by <see cref="DefaultOwner"/> and <see cref="DefaultRepository"/>:
    /// publishing a GitHub release there with a higher version tag is all the
    /// owner has to do for every installed copy to be notified on next start.
    /// </summary>
    public sealed class UpdateService
    {
        /// <summary>
        /// GitHub account and repository that publishes GameDrop releases.
        /// Change these two values (or pass them to the constructor) if the
        /// release repository lives somewhere else; no other change is needed.
        /// </summary>
        public const string DefaultOwner = "cg409";
        public const string DefaultRepository = "GameDrop";
        public const string GitHubApiBase = "https://api.github.com";

        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);
        private static readonly HttpClient SharedClient = new HttpClient
        {
            Timeout = RequestTimeout
        };

        private readonly IAppLogger _logger;
        private readonly string _owner;
        private readonly string _repository;
        private readonly HttpClient _httpClient;
        private readonly Func<Version> _currentVersion;

        public UpdateService(
            IAppLogger logger = null,
            string owner = null,
            string repository = null,
            HttpClient httpClient = null,
            Func<Version> currentVersion = null)
        {
            _logger = logger ?? NullAppLogger.Instance;
            _owner = NormalizeSegment(owner, DefaultOwner);
            _repository = NormalizeSegment(repository, DefaultRepository);
            _httpClient = httpClient ?? SharedClient;
            _currentVersion = currentVersion
                ?? (() => typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0, 0));
        }

        public string Owner
        {
            get { return _owner; }
        }

        public string Repository
        {
            get { return _repository; }
        }

        public string RepositorySlug
        {
            get { return _owner + "/" + _repository; }
        }

        public string RepositoryUrl
        {
            get { return "https://github.com/" + _owner + "/" + _repository; }
        }

        public string ReleasesPageUrl
        {
            get { return RepositoryUrl + "/releases/latest"; }
        }

        public string LatestReleaseApiUrl
        {
            get
            {
                return GitHubApiBase + "/repos/" + Uri.EscapeDataString(_owner)
                    + "/" + Uri.EscapeDataString(_repository) + "/releases/latest";
            }
        }

        /// <summary>
        /// Fetches the latest published release and compares it with the
        /// running version. Returns a result instead of throwing.
        /// </summary>
        public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            var current = _currentVersion() ?? new Version(0, 0, 0, 0);
            var result = new UpdateCheckResult
            {
                CurrentVersion = FormatVersion(current),
                ReleaseUrl = ReleasesPageUrl,
                DownloadUrl = ReleasesPageUrl,
                CheckedAt = DateTimeOffset.Now
            };

            try
            {
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(RequestTimeout);
                    using (var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl))
                    {
                        request.Headers.TryAddWithoutValidation("User-Agent", "GameDrop/" + result.CurrentVersion);
                        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                        using (var response = await _httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false))
                        {
                            if (response.StatusCode == HttpStatusCode.NotFound)
                            {
                                result.ErrorMessage = "No published release was found for " + RepositorySlug + " yet.";
                                return result;
                            }

                            if (!response.IsSuccessStatusCode)
                            {
                                result.ErrorMessage = "GitHub answered with status " + (int)response.StatusCode + ".";
                                return result;
                            }

                            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            var release = JsonConvert.DeserializeObject<GitHubRelease>(json);
                            if (release == null || string.IsNullOrWhiteSpace(release.TagName))
                            {
                                result.ErrorMessage = "The latest release could not be read.";
                                return result;
                            }

                            result.Succeeded = true;
                            result.TagName = release.TagName.Trim();
                            result.ReleaseName = string.IsNullOrWhiteSpace(release.Name)
                                ? result.TagName
                                : release.Name.Trim();
                            result.ReleaseNotes = release.Body ?? string.Empty;
                            result.ReleaseUrl = IsWebUrl(release.HtmlUrl) ? release.HtmlUrl : ReleasesPageUrl;

                            var parsed = ParseVersion(release.TagName);
                            result.LatestVersion = parsed != null ? FormatVersion(parsed) : result.TagName;
                            var asset = PickDownloadAsset(release.Assets);
                            if (asset != null)
                            {
                                result.DownloadUrl = asset.BrowserDownloadUrl.Trim();
                                result.DownloadName = asset.Name.Trim();
                                result.DownloadSize = asset.Size > 0 ? asset.Size : 0;
                                result.DownloadSha256 = ParseSha256Digest(asset.Digest);
                            }
                            else
                            {
                                result.DownloadUrl = result.ReleaseUrl;
                            }

                            result.IsUpdateAvailable = !release.Draft
                                && !release.Prerelease
                                && parsed != null
                                && IsNewerVersion(parsed, current);
                            result.CanInstallUpdate = result.IsUpdateAvailable
                                && CanInstallAsset(asset);
                            return result;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                result.ErrorMessage = "The update check timed out.";
                return result;
            }
            catch (Exception exception)
            {
                _logger.Warn("Updates", "The update check could not reach GitHub.", exception);
                result.ErrorMessage = "GitHub could not be reached.";
                return result;
            }
        }

        /// <summary>
        /// Parses a release tag such as "v0.2.0", "0.2.0" or "GameDrop v0.2.0"
        /// into a four-part version. Returns null when no version is present.
        /// </summary>
        public static Version ParseVersion(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var text = value.Trim();
            var match = Regex.Match(text, @"(?:^|[^\d])(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.(\d+))?");
            if (!match.Success)
            {
                return null;
            }

            int major;
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out major))
            {
                return null;
            }

            var minor = 0;
            var build = 0;
            var revision = 0;
            if (match.Groups[2].Success
                && !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out minor))
            {
                return null;
            }

            if (match.Groups[3].Success
                && !int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out build))
            {
                return null;
            }

            if (match.Groups[4].Success
                && !int.TryParse(match.Groups[4].Value, NumberStyles.None, CultureInfo.InvariantCulture, out revision))
            {
                return null;
            }

            return new Version(major, minor, build, revision);
        }

        /// <summary>
        /// True when <paramref name="candidate"/> is strictly newer than
        /// <paramref name="current"/>, comparing missing parts as zero.
        /// </summary>
        public static bool IsNewerVersion(Version candidate, Version current)
        {
            if (candidate == null || current == null)
            {
                return false;
            }

            return Normalize(candidate) > Normalize(current);
        }

        /// <summary>
        /// True when a release tag names a version newer than the running one.
        /// </summary>
        public static bool IsNewerVersion(string tag, Version current)
        {
            return IsNewerVersion(ParseVersion(tag), current);
        }

        public static string FormatVersion(Version version)
        {
            if (version == null)
            {
                return "0.0.0";
            }

            var normalized = Normalize(version);
            if (normalized.Revision > 0)
            {
                return normalized.ToString(4);
            }

            return normalized.ToString(3);
        }

        private static Version Normalize(Version version)
        {
            return new Version(
                Math.Max(0, version.Major),
                Math.Max(0, version.Minor),
                Math.Max(0, version.Build),
                Math.Max(0, version.Revision));
        }

        /// <summary>
        /// Reads GitHub's asset digest (for example "sha256:abc...") and
        /// returns the lowercase hex digest, or null when it is absent or not
        /// a SHA-256 value.
        /// </summary>
        public static string ParseSha256Digest(string digest)
        {
            if (string.IsNullOrWhiteSpace(digest))
            {
                return null;
            }

            var text = digest.Trim();
            const string prefix = "sha256:";
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var hex = text.Substring(prefix.Length).Trim();
            if (hex.Length != 64)
            {
                return null;
            }

            for (var index = 0; index < hex.Length; index++)
            {
                var character = hex[index];
                var isHex = (character >= '0' && character <= '9')
                    || (character >= 'a' && character <= 'f')
                    || (character >= 'A' && character <= 'F');
                if (!isHex)
                {
                    return null;
                }
            }

            return hex.ToLowerInvariant();
        }

        private static bool CanInstallAsset(GitHubReleaseAsset asset)
        {
            return asset != null
                && !string.IsNullOrWhiteSpace(asset.Name)
                && asset.Name.Trim().EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                && asset.Size > 0
                && ParseSha256Digest(asset.Digest) != null
                && IsHttpsUrl(asset.BrowserDownloadUrl);
        }

        private static bool IsHttpsUrl(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            Uri uri;
            return Uri.TryCreate(value.Trim(), UriKind.Absolute, out uri)
                && uri.Scheme == Uri.UriSchemeHttps;
        }

        private static GitHubReleaseAsset PickDownloadAsset(IList<GitHubReleaseAsset> assets)
        {
            if (assets == null || assets.Count == 0)
            {
                return null;
            }

            GitHubReleaseAsset fallback = null;
            foreach (var asset in assets)
            {
                if (asset == null
                    || string.IsNullOrWhiteSpace(asset.Name)
                    || !IsWebUrl(asset.BrowserDownloadUrl))
                {
                    continue;
                }

                var name = asset.Name.Trim();
                if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    if (name.IndexOf("portable", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return asset;
                    }

                    if (fallback == null)
                    {
                        fallback = asset;
                    }
                }
                else if (fallback == null
                    && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    fallback = asset;
                }
            }

            return fallback;
        }

        private static bool IsWebUrl(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            Uri uri;
            return Uri.TryCreate(value.Trim(), UriKind.Absolute, out uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
        }

        private static string NormalizeSegment(string value, string fallback)
        {
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }
    }
}
