using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Forms = System.Windows.Forms;

namespace GameDrop.App.Infrastructure
{
    public interface IDialogService
    {
        string PickFolder(string title, string description, string initialDirectory = null);
        Task<bool> ConfirmAsync(string title, string message, string confirmText, string cancelText);
        void OpenFolder(string path);
        void OpenUrl(string url);
        void CopyText(string text);
    }

    public sealed class DialogService : IDialogService
    {
        private Func<string, string, string, string, Task<bool>> _confirmHandler;

        /// <summary>
        /// Connects confirmations to the in-window dialog card owned by the
        /// main view model. Called once during startup, before any view model
        /// can ask for confirmation.
        /// </summary>
        public void AttachConfirmHandler(Func<string, string, string, string, Task<bool>> handler)
        {
            _confirmHandler = handler;
        }

        public string PickFolder(
            string title,
            string description,
            string initialDirectory = null)
        {
            using (var dialog = new Forms.FolderBrowserDialog())
            {
                dialog.Description = string.IsNullOrWhiteSpace(description) ? title : description;
                dialog.ShowNewFolderButton = true;
                if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
                {
                    dialog.SelectedPath = initialDirectory;
                }

                return dialog.ShowDialog() == Forms.DialogResult.OK
                    ? dialog.SelectedPath
                    : null;
            }
        }

        public Task<bool> ConfirmAsync(
            string title,
            string message,
            string confirmText,
            string cancelText)
        {
            var handler = _confirmHandler;
            if (handler == null)
            {
                // No window host is attached (for example during shutdown):
                // treat the request as cancelled rather than falling back to a
                // native message box.
                return Task.FromResult(false);
            }

            return handler(title, message, confirmText, cancelText);
        }

        public void OpenFolder(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("A folder path is required.", nameof(path));
            }

            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"")
                {
                    UseShellExecute = true
                });
                return;
            }

            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"")
                {
                    UseShellExecute = true
                });
                return;
            }

            throw new DirectoryNotFoundException("The folder does not exist: " + path);
        }

        public void OpenUrl(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)
                || (uri.Scheme != Uri.UriSchemeHttps
                    && uri.Scheme != Uri.UriSchemeHttp))
            {
                throw new ArgumentException(
                    "Only HTTP and HTTPS links can be opened.",
                    nameof(url));
            }

            Process.Start(new ProcessStartInfo(uri.AbsoluteUri)
            {
                UseShellExecute = true
            });
        }

        public void CopyText(string text)
        {
            if (text == null)
            {
                return;
            }

            Clipboard.SetText(text);
        }
    }
}
