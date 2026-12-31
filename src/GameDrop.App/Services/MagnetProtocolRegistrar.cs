using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using GameDrop.App.Infrastructure;
using Microsoft.Win32;

namespace GameDrop.App.Services
{
    /// <summary>
    /// Registers GameDrop as the per-user magnet: protocol handler and makes it
    /// the current user's default for magnet links.
    ///
    /// Registering the HKCU software classes makes GameDrop a known handler;
    /// writing the per-user UserChoice / UserChoiceLatest association (through
    /// <see cref="UserChoiceAssociation"/>) is what makes Windows hand magnet:
    /// URIs straight to this executable without a picker or the Windows
    /// Settings page. Unregistering removes only keys owned by GameDrop and
    /// leaves another app's magnet choice untouched.
    ///
    /// The registration is intentionally idempotent: values are only written
    /// when they actually change, and an already valid UserChoice hash is left
    /// alone so its timestamp stays stable across launches.
    /// </summary>
    public static class MagnetProtocolRegistrar
    {
        private const string ApplicationRegistryName = "GameDrop";
        private const string MagnetProgId = "GameDrop.Magnet";
        private const string MagnetProtocol = "magnet";
        private const string ApplicationDescription =
            "Magnet link game downloader.";

        /// <summary>
        /// The reason the last registration or removal failed, or null on
        /// success. Suitable for a short notification next to the log entry.
        /// </summary>
        public static string LastError { get; private set; }

        /// <summary>
        /// Writes the current user's magnet: handler registration and sets
        /// GameDrop as the default magnet app. Returns true only when Windows
        /// resolves magnet: links to this executable afterwards.
        /// </summary>
        public static bool TryRegister(IAppLogger logger)
        {
            LastError = null;
            try
            {
                var executable = GetExecutablePath();
                if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
                {
                    return FailRegistration(
                        logger,
                        "The executable path is unavailable.",
                        executable);
                }

                var command = "\"" + executable + "\" \"%1\"";
                var icon = "\"" + executable + "\",0";
                var changed = RegisterClasses(executable, command, icon);

                var choice = UserChoiceAssociation.SetDefault(MagnetProtocol, MagnetProgId, logger);
                if (!choice.Succeeded)
                {
                    // Roll the class registration back so an ON toggle that
                    // could not claim the default leaves no half-on state.
                    var rolledBack = RemoveGameDropClasses(executable);
                    if (changed || rolledBack)
                    {
                        NotifyShellOfAssociationChange();
                    }

                    return FailRegistration(
                        logger,
                        choice.Error ?? "Windows did not accept the magnet association.",
                        executable);
                }

                changed |= choice.Changed;
                if (changed)
                {
                    NotifyShellOfAssociationChange();
                    logger.Info(
                        "Downloads",
                        "Registered GameDrop as the default magnet: protocol handler at '"
                        + executable + "'.");
                }
                else
                {
                    logger.Info(
                        "Downloads",
                        "Magnet: protocol handler is already registered and set as the default at '"
                        + executable + "'.");
                }

                return true;
            }
            catch (Exception exception)
            {
                logger.Warn("Downloads", "The magnet: protocol handler could not be registered.", exception);
                LastError = exception.Message;
                return false;
            }
        }

        /// <summary>
        /// Removes the current user's GameDrop magnet registration and default
        /// choice. Only keys, values and UserChoice data owned by GameDrop are
        /// removed, so a registration or default that belongs to another
        /// torrent client is never touched.
        /// </summary>
        public static bool Unregister(IAppLogger logger)
        {
            LastError = null;
            try
            {
                var executable = GetExecutablePath();

                // Clear the default choice first so Explorer never points at a
                // ProgId whose class registration is being removed.
                var choice = UserChoiceAssociation.ClearDefault(MagnetProtocol, MagnetProgId);
                if (!choice.Succeeded)
                {
                    LastError = choice.Error ?? "Windows did not release the magnet association.";
                    logger.Warn(
                        "Downloads",
                        "The magnet: default choice could not be cleared: " + LastError);
                    return false;
                }

                var changed = choice.Changed;
                changed |= RemoveGameDropClasses(executable);

                if (changed)
                {
                    NotifyShellOfAssociationChange();
                    logger.Info("Downloads", "Unregistered the magnet: protocol handler and default choice.");
                }
                else
                {
                    logger.Info("Downloads", "The magnet: protocol handler was not registered; nothing to remove.");
                }

                return true;
            }
            catch (Exception exception)
            {
                logger.Warn("Downloads", "The magnet: protocol handler could not be removed.", exception);
                LastError = exception.Message;
                return false;
            }
        }

        /// <summary>
        /// Startup reconciliation for the saved "magnet handling off" state.
        /// Cleans up GameDrop's own leftovers (for example after an interrupted
        /// uninstall or an older build) without touching another app's choice.
        /// </summary>
        public static void ReconcileDisabled(IAppLogger logger)
        {
            try
            {
                if (!HasGameDropRegistration())
                {
                    return;
                }

                logger.Info("Downloads", "Magnet handling is off; removing leftover GameDrop magnet registration.");
                Unregister(logger);
            }
            catch (Exception exception)
            {
                logger.Warn("Downloads", "Leftover magnet registration could not be cleaned up.", exception);
            }
        }

        /// <summary>
        /// True when Windows currently resolves magnet: to this executable.
        /// </summary>
        public static bool IsDefaultHandler()
        {
            try
            {
                var executable = GetExecutablePath();
                if (string.IsNullOrWhiteSpace(executable))
                {
                    return false;
                }

                var associated = QueryAssociation(AssocString.Executable);
                return !string.IsNullOrWhiteSpace(associated)
                    && string.Equals(
                        NormalizePath(associated),
                        NormalizePath(executable),
                        StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// True when the current user's magnet choice points at GameDrop.
        /// </summary>
        public static bool OwnsMagnetChoice()
        {
            try
            {
                return UserChoiceAssociation.OwnsProtocol(MagnetProtocol, MagnetProgId);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// The friendly name Windows currently resolves for magnet: links, for
        /// example "GameDrop" or "qBittorrent". Returns null when no app is
        /// associated yet.
        /// </summary>
        public static string GetCurrentHandlerName()
        {
            try
            {
                var name = QueryAssociation(AssocString.FriendlyAppName);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    return name;
                }

                var executable = QueryAssociation(AssocString.Executable);
                if (!string.IsNullOrWhiteSpace(executable))
                {
                    return Path.GetFileNameWithoutExtension(executable.Trim().Trim('"'));
                }
            }
            catch
            {
                // The caller only uses this for presentation.
            }

            return null;
        }

        private static bool FailRegistration(
            IAppLogger logger,
            string error,
            string executable)
        {
            LastError = error;
            logger.Warn(
                "Downloads",
                "The magnet: protocol handler could not be set as the default"
                + (string.IsNullOrWhiteSpace(executable) ? string.Empty : " at '" + executable + "'")
                + ": " + error);
            return false;
        }

        private static bool RegisterClasses(string executable, string command, string icon)
        {
            var changed = false;

            using (var magnet = Registry.CurrentUser.CreateSubKey(@"Software\Classes\magnet"))
            {
                if (magnet == null)
                {
                    throw new InvalidOperationException("Could not create the magnet class key.");
                }

                changed |= SetValueIfDifferent(magnet, null, "URL:Magnet link");
                changed |= SetValueIfDifferent(magnet, "URL Protocol", string.Empty);
                changed |= SetValueIfDifferent(magnet, "Content Type", "application/x-magnet");

                using (var iconKey = magnet.CreateSubKey("DefaultIcon"))
                {
                    if (iconKey != null)
                    {
                        changed |= SetValueIfDifferent(iconKey, null, icon);
                    }
                }

                using (var commandKey = magnet.CreateSubKey(@"shell\open\command"))
                {
                    if (commandKey != null)
                    {
                        changed |= SetValueIfDifferent(commandKey, null, command);
                    }
                }

                using (var openWith = magnet.CreateSubKey("OpenWithProgids"))
                {
                    if (openWith != null && openWith.GetValue(MagnetProgId, null) == null)
                    {
                        openWith.SetValue(MagnetProgId, new byte[0], RegistryValueKind.None);
                        changed = true;
                    }
                }
            }

            using (var progId = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + MagnetProgId))
            {
                if (progId == null)
                {
                    throw new InvalidOperationException("Could not create the GameDrop.Magnet ProgId key.");
                }

                changed |= SetValueIfDifferent(progId, null, "Magnet link");
                changed |= SetValueIfDifferent(progId, "URL Protocol", string.Empty);
                changed |= SetValueIfDifferent(progId, "FriendlyTypeName", "Magnet link");

                using (var iconKey = progId.CreateSubKey("DefaultIcon"))
                {
                    if (iconKey != null)
                    {
                        changed |= SetValueIfDifferent(iconKey, null, icon);
                    }
                }

                using (var commandKey = progId.CreateSubKey(@"shell\open\command"))
                {
                    if (commandKey != null)
                    {
                        changed |= SetValueIfDifferent(commandKey, null, command);
                    }
                }
            }

            using (var application = Registry.CurrentUser.CreateSubKey(
                @"Software\Classes\Applications\GameDrop.exe"))
            {
                if (application == null)
                {
                    throw new InvalidOperationException("Could not create the GameDrop.exe application key.");
                }

                changed |= SetValueIfDifferent(application, "FriendlyAppName", "GameDrop");

                using (var supported = application.CreateSubKey("SupportedTypes"))
                {
                    if (supported != null)
                    {
                        changed |= SetValueIfDifferent(supported, MagnetProtocol, string.Empty);
                    }
                }

                using (var commandKey = application.CreateSubKey(@"shell\open\command"))
                {
                    if (commandKey != null)
                    {
                        changed |= SetValueIfDifferent(commandKey, null, command);
                    }
                }
            }

            using (var capabilities = Registry.CurrentUser.CreateSubKey(
                @"Software\GameDrop\Capabilities"))
            {
                if (capabilities == null)
                {
                    throw new InvalidOperationException("Could not create the GameDrop capabilities key.");
                }

                changed |= SetValueIfDifferent(capabilities, "ApplicationName", "GameDrop");
                changed |= SetValueIfDifferent(capabilities, "ApplicationDescription", ApplicationDescription);
                changed |= SetValueIfDifferent(capabilities, "ApplicationIcon", icon);

                using (var urls = capabilities.CreateSubKey("URLAssociations"))
                {
                    if (urls != null)
                    {
                        changed |= SetValueIfDifferent(urls, MagnetProtocol, MagnetProgId);
                    }
                }
            }

            using (var registered = Registry.CurrentUser.CreateSubKey(
                @"Software\RegisteredApplications"))
            {
                if (registered == null)
                {
                    throw new InvalidOperationException("Could not update RegisteredApplications.");
                }

                changed |= SetValueIfDifferent(
                    registered,
                    ApplicationRegistryName,
                    @"Software\GameDrop\Capabilities");
            }

            return changed;
        }

        private static bool RemoveGameDropClasses(string executable)
        {
            var changed = false;

            changed |= DeleteTreeIfExists(@"Software\Classes\" + MagnetProgId);
            changed |= DeleteTreeIfExists(@"Software\Classes\Applications\GameDrop.exe");
            changed |= DeleteTreeIfExists(@"Software\GameDrop\Capabilities");

            using (var registered = Registry.CurrentUser.OpenSubKey(
                @"Software\RegisteredApplications",
                writable: true))
            {
                if (registered != null
                    && registered.GetValue(ApplicationRegistryName) != null)
                {
                    registered.DeleteValue(ApplicationRegistryName, false);
                    changed = true;
                }
            }

            // The generic magnet class is shared by convention. Remove it
            // only while its command still points at this GameDrop build;
            // otherwise just detach our OpenWithProgids entry.
            var command = ReadValue(@"Software\Classes\magnet\shell\open\command", null);
            if (IsGameDropCommand(command, executable))
            {
                changed |= DeleteTreeIfExists(@"Software\Classes\magnet");
            }
            else
            {
                using (var openWith = Registry.CurrentUser.OpenSubKey(
                    @"Software\Classes\magnet\OpenWithProgids",
                    writable: true))
                {
                    if (openWith != null && openWith.GetValue(MagnetProgId, null) != null)
                    {
                        openWith.DeleteValue(MagnetProgId, false);
                        changed = true;
                    }
                }
            }

            return changed;
        }

        private static bool HasGameDropRegistration()
        {
            try
            {
                if (OwnsMagnetChoice())
                {
                    return true;
                }

                if (KeyExists(@"Software\Classes\" + MagnetProgId)
                    || KeyExists(@"Software\Classes\Applications\GameDrop.exe")
                    || KeyExists(@"Software\GameDrop\Capabilities"))
                {
                    return true;
                }

                var registeredApplications = ReadValue(@"Software\RegisteredApplications", ApplicationRegistryName);
                if (!string.IsNullOrEmpty(registeredApplications))
                {
                    return true;
                }

                var command = ReadValue(@"Software\Classes\magnet\shell\open\command", null);
                return IsGameDropCommand(command, GetExecutablePath());
            }
            catch
            {
                return false;
            }
        }

        private static bool KeyExists(string path)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(path))
            {
                return key != null;
            }
        }

        private static bool SetValueIfDifferent(RegistryKey key, string name, string value)
        {
            var existing = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (string.Equals(existing, value, StringComparison.Ordinal))
            {
                return false;
            }

            key.SetValue(name, value, RegistryValueKind.String);
            return true;
        }

        private static bool DeleteTreeIfExists(string path)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(path))
            {
                if (key == null)
                {
                    return false;
                }
            }

            Registry.CurrentUser.DeleteSubKeyTree(path, false);
            return true;
        }

        private static string ReadValue(string path, string name)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(path))
            {
                return key == null
                    ? null
                    : key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            }
        }

        private static bool IsGameDropCommand(string command, string executable)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(executable)
                && command.IndexOf(executable, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return command.IndexOf("GameDrop.exe", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetExecutablePath()
        {
            try
            {
                using (var process = Process.GetCurrentProcess())
                {
                    if (process.MainModule != null
                        && !string.IsNullOrWhiteSpace(process.MainModule.FileName))
                    {
                        return process.MainModule.FileName;
                    }
                }
            }
            catch
            {
                // Fall back to the entry assembly below.
            }

            var assembly = Assembly.GetEntryAssembly();
            return assembly == null ? null : assembly.Location;
        }

        private static string QueryAssociation(AssocString value)
        {
            uint length = 0;
            AssocQueryString(AssocFlags.None, value, MagnetProtocol, null, null, ref length);
            if (length == 0)
            {
                return null;
            }

            var buffer = new StringBuilder((int)length);
            var result = AssocQueryString(
                AssocFlags.None,
                value,
                MagnetProtocol,
                null,
                buffer,
                ref length);
            return result == 0 ? buffer.ToString() : null;
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            try
            {
                return Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\');
            }
            catch
            {
                return path.Trim().Trim('"').TrimEnd('\\');
            }
        }

        private static void NotifyShellOfAssociationChange()
        {
            try
            {
                SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
            }
            catch
            {
                // Best effort: the associations are still written.
            }
        }

        [DllImport("Shlwapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint AssocQueryString(
            AssocFlags flags,
            AssocString str,
            string association,
            string extra,
            StringBuilder output,
            ref uint outputLength);

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(
            int eventId,
            uint flags,
            IntPtr item1,
            IntPtr item2);

        private enum AssocFlags : uint
        {
            None = 0
        }

        private enum AssocString : uint
        {
            Executable = 2,
            FriendlyDocName = 3,
            FriendlyAppName = 4
        }
    }
}
