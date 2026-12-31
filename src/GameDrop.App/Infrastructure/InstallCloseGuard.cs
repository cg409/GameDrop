using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace GameDrop.App.Infrastructure
{
    /// <summary>
    /// Decides whether closing GameDrop needs a warning first. Downloads are
    /// always safe to interrupt, but an active installation is driven by an
    /// elevated helper that keeps writing files after the window disappears.
    /// Keeping the wording and the decision here makes them testable without
    /// creating a window.
    /// </summary>
    public static class InstallCloseGuard
    {
        public const string Title = "Close GameDrop while installing?";
        public const string ConfirmText = "Close anyway";
        public const string CancelText = "Keep installing";

        private const int MaxListedTitles = 3;

        /// <summary>
        /// True only when at least one item is queued or installing and the
        /// window has not already been cleared to close (by the user's own
        /// confirmation or by Windows ending the session).
        /// </summary>
        public static bool RequiresConfirmation(bool hasActiveInstalls, bool allowClose)
        {
            return hasActiveInstalls && !allowClose;
        }

        /// <summary>
        /// Builds the confirmation card body. Lists up to three active
        /// installs by name, collapsing the rest into "and N more".
        /// </summary>
        public static string BuildMessage(IEnumerable<string> activeTitles)
        {
            var titles = new List<string>();
            var total = 0;
            if (activeTitles != null)
            {
                foreach (var raw in activeTitles)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        continue;
                    }

                    total++;
                    if (titles.Count < MaxListedTitles)
                    {
                        titles.Add(raw.Trim());
                    }
                }
            }

            var message = "An installation is still active. Closing GameDrop now can corrupt it — "
                + "the installer can keep writing files in the background while GameDrop is no longer tracking its progress.";

            if (titles.Count > 0)
            {
                message += "\n\nInstalling: " + string.Join(", ", titles);
                var remaining = total - titles.Count;
                if (remaining > 0)
                {
                    message += " and " + remaining + " more";
                }
            }

            message += "\n\nChoose Keep installing to let it finish safely.";
            return message;
        }

        /// <summary>
        /// Returns true when closing is allowed. Without active installs (or
        /// once closing is already allowed) no prompt is shown. Otherwise the
        /// confirmation callback decides: true only when the user explicitly
        /// confirms; cancelling, Esc or a missing host keeps the window open.
        /// </summary>
        public static async Task<bool> ConfirmCloseAsync(
            bool hasActiveInstalls,
            Func<bool> isCloseAllowed,
            IEnumerable<string> activeTitles,
            Func<string, string, string, string, Task<bool>> showConfirm)
        {
            var allowed = isCloseAllowed != null && isCloseAllowed();
            if (!RequiresConfirmation(hasActiveInstalls, allowed))
            {
                return true;
            }

            if (showConfirm == null)
            {
                return false;
            }

            return await showConfirm(Title, BuildMessage(activeTitles), ConfirmText, CancelText);
        }
    }
}
