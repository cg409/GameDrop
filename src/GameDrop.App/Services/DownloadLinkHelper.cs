using System;
using MonoTorrent;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Validates and normalizes links accepted by the add dialog: magnet URIs
    /// and direct HTTP/HTTPS download links.
    /// </summary>
    public static class DownloadLinkHelper
    {
        public static bool TryNormalize(string raw, out string normalized, out bool isDirect)
        {
            normalized = null;
            isDirect = false;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var trimmed = raw.Trim().Trim('"', '\'');
            if (trimmed.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
            {
                MagnetLink magnet;
                if (!MagnetLink.TryParse(trimmed, out magnet))
                {
                    return false;
                }

                normalized = trimmed;
                isDirect = false;
                return true;
            }

            string url;
            if (TryNormalizeHttpUrl(trimmed, out url))
            {
                normalized = url;
                isDirect = true;
                return true;
            }

            return false;
        }

        public static bool IsHttpUrl(string value)
        {
            string url;
            return TryNormalizeHttpUrl(value, out url);
        }

        public static bool TryNormalizeHttpUrl(string raw, out string normalized)
        {
            normalized = null;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var trimmed = raw.Trim().Trim('"', '\'');
            Uri uri;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out uri))
            {
                return false;
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(uri.Host))
            {
                return false;
            }

            normalized = uri.AbsoluteUri;
            return true;
        }
    }
}
