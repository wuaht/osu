// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using Microsoft.Win32;
using osu.Desktop.IPC;
using osu.Desktop.Security;
using osu.Framework.Platform;
using osu.Game;
using osu.Game.Automation;
using osu.Desktop.Updater;
using osu.Framework;
using osu.Framework.Logging;
using osu.Game.Updater;
using osu.Desktop.MacOS;
using osu.Desktop.Windows;
using osu.Framework.Allocation;
using osu.Game.Configuration;
using osu.Game.Database;
using osu.Game.IO;
using osu.Game.IPC;
using osu.Game.Online.API;
using osu.Game.Performance;
using osu.Game.Utils;
using osu.Game.MapsetVerifier.UI;
using osu.Game.Screens.Edit;

namespace osu.Desktop
{
    internal partial class OsuGameDesktop : OsuGame
    {
        private OsuSchemeLinkIPCChannel? osuSchemeLinkIPCChannel;
        private ArchiveImportIPCChannel? archiveImportIPCChannel;

        [Cached(typeof(IHighPerformanceSessionManager))]
        private readonly HighPerformanceSessionManager highPerformanceSessionManager = new HighPerformanceSessionManager();

        public bool IsFirstRun { get; init; }

        public bool EnableWebSocketServer { get; init; }

        public OsuGameDesktop(string[]? args = null)
            : base(args)
        {
            Editor.CreateVerifyScreen = () => new VerifierScreen();
        }

        public override StableStorage? GetStorageForStableInstall()
        {
            try
            {
                if (Host is DesktopGameHost desktopHost)
                {
                    string? stablePath = getStableInstallPath();
                    if (!string.IsNullOrEmpty(stablePath))
                        return new StableStorage(stablePath, desktopHost);
                }
            }
            catch (Exception)
            {
                Logger.Log("Could not find a stable install", LoggingTarget.Runtime, LogLevel.Important);
            }

            return null;
        }

        private string? getStableInstallPath()
        {
            static bool checkExists(string p) => Directory.Exists(Path.Combine(p, "Songs")) || File.Exists(Path.Combine(p, "osu!.cfg"));

            string? stableInstallPath;

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    stableInstallPath = getStableInstallPathFromRegistry("osustable.File.osz");

                    if (!string.IsNullOrEmpty(stableInstallPath) && checkExists(stableInstallPath))
                        return stableInstallPath;

                    stableInstallPath = getStableInstallPathFromRegistry("osu!");

                    if (!string.IsNullOrEmpty(stableInstallPath) && checkExists(stableInstallPath))
                        return stableInstallPath;
                }
                catch
                {
                }
            }

            stableInstallPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"osu!");
            if (checkExists(stableInstallPath))
                return stableInstallPath;

            stableInstallPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".osu");
            if (checkExists(stableInstallPath))
                return stableInstallPath;

            return null;
        }

        [SupportedOSPlatform("windows")]
        private string? getStableInstallPathFromRegistry(string progId)
        {
            using (RegistryKey? key = Registry.ClassesRoot.OpenSubKey(progId))
                return key?.OpenSubKey(WindowsAssociationManager.SHELL_OPEN_COMMAND)?.GetValue(string.Empty)?.ToString()?.Split('"')[1].Replace("osu!.exe", "");
        }

        public static bool IsPackageManaged => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OSU_EXTERNAL_UPDATE_PROVIDER"));

        protected override UpdateManager CreateUpdateManager()
        {
            // If this is the first time we've run the game, ie it is being installed,
            // reset the user's release stream specified by the installation target.
            //
            // This ensures that if a user is trying to recover from a failed startup, it will keep them
            // on the stream which is imminently being reinstalled.
            if (IsFirstRun)
                LocalConfig.SetValue(OsuSetting.ReleaseStream, Version.Contains("-nightly") || Version.Contains("-tachyon") ? ReleaseStream.Tachyon : ReleaseStream.Lazer);

            if (IsPackageManaged)
                return new NoActionUpdateManager();

            return new VelopackUpdateManager();
        }

        public override bool RestartAppWhenExited()
        {
            if (IsPackageManaged || !IsDeployedBuild)
                return false;

            RestartOnExitAction = () => Velopack.UpdateExe.Start(waitPid: (uint)Environment.ProcessId);
            return true;
        }

        protected override void LoadComplete()
        {
            // this is done before `base.LoadComplete` so that the game can immediately register data sources.
            if (EnableWebSocketServer)
            {
                var provider = new OsuWebSocketProvider();
                Add(provider);
                Dependencies.CacheAs<IWebSocketProvider>(provider);
            }

            base.LoadComplete();

            if (AutomationBridge.FromEnvironment() is AutomationBridge automationBridge)
                Add(automationBridge);

            LoadComponentAsync(new DiscordRichPresence(), Add);

            switch (RuntimeInfo.OS)
            {
                case RuntimeInfo.Platform.Windows:
                    LoadComponentAsync(new GameplayWinKeyBlocker(), Add);

                    if (OperatingSystem.IsWindows() && API is APIAccess apiAccess)
                        apiAccess.WebSession.Browser = new WebView2SessionBrowser(Storage.GetFullPath(@"webview", true));
                    break;

                case RuntimeInfo.Platform.macOS when !IsPackageManaged && IsDeployedBuild:
                    if (!IsPackageManaged && IsDeployedBuild)
                        LoadComponentAsync(new MacOSAppLocationChecker(), Add);
                    break;
            }

            LoadComponentAsync(new ElevatedPrivilegesChecker(), Add);

            osuSchemeLinkIPCChannel = new OsuSchemeLinkIPCChannel(Host, this);
            archiveImportIPCChannel = new ArchiveImportIPCChannel(Host, this);
        }

        [SupportedOSPlatform("windows")]
        private void moveToOtherDesktop(IntPtr hwnd, int attemptsLeft)
        {
            // the window only becomes known to virtual desktops once it is shown after the first frame.
            if (!VirtualDesktopMover.TryMove(hwnd, attemptsLeft == 0))
                Scheduler.AddDelayed(() => moveToOtherDesktop(hwnd, attemptsLeft - 1), 50);
        }

        /// <summary>
        /// Whether this debug build runs against the installed client's data folder (see <see cref="Program"/>).
        /// It then uses the installed client's settings and account on the production server, instead of the separate development ones.
        /// </summary>
        private static bool usesInstalledData => Environment.GetEnvironmentVariable(RealmAccess.USE_INSTALLED_DATA_ENVIRONMENT_VARIABLE) == @"1";

        public override bool UseDevelopmentServer => base.UseDevelopmentServer && !usesInstalledData;

        public override void SetHost(GameHost host)
        {
            // before the settings and database are loaded, so the backup holds their state from before this session.
            if (UseDevelopmentServer != base.UseDevelopmentServer)
                backUpInstalledData(host.Storage);

            base.SetHost(host);

            // Apple operating systems use a better icon provided via external assets.
            if (!RuntimeInfo.IsApple)
            {
                var iconStream = Assembly.GetExecutingAssembly().GetManifestResourceStream(GetType(), "lazer.ico");
                if (iconStream != null)
                    host.Window.SetIconFromStream(iconStream);
            }

            host.Window.Title = Name;

            if (Environment.GetEnvironmentVariable(AutomationBridge.PORT_VARIABLE) != null)
            {
                // keep the automated instance off the user's main monitor.
                if (host.Window.Displays.FirstOrDefault(d => d.Index == 1) is Display second && !second.Equals(host.Window.CurrentDisplayBindable.Value))
                {
                    displayBeforeAutomation = host.Window.CurrentDisplayBindable.Value;
                    host.Window.CurrentDisplayBindable.Value = second;
                }

                // the window is created hidden and shown after the first frame; it stays cloaked until it is moved, so it never appears on the user's desktop.
                if (OperatingSystem.IsWindows() && VirtualDesktopMover.Begin() is var hwnd && hwnd != IntPtr.Zero)
                    moveToOtherDesktop(hwnd, 200);
            }
        }

        private const string installed_data_backup_directory = @"dev-backups";
        private const int installed_data_backups_kept = 10;

        /// <summary>
        /// Copies the installed client's settings and database into a timestamped backup, as a debug build may break them.
        /// Only the newest <see cref="installed_data_backups_kept"/> backups are kept.
        /// </summary>
        private static void backUpInstalledData(Storage storage)
        {
            try
            {
                string backupPath = Path.Combine(installed_data_backup_directory, DateTime.Now.ToString(@"yyyy-MM-dd_HH-mm-ss"));

                var files = storage.GetFiles(string.Empty, @"*.ini")
                                   .Concat(storage.GetFiles(string.Empty, @"*.json"))
                                   .Append(OsuGameBase.CLIENT_DATABASE_FILENAME)
                                   .Where(storage.Exists);

                foreach (string file in files)
                {
                    using (var source = storage.GetStream(file))
                    using (var target = storage.CreateFileSafely(Path.Combine(backupPath, file)))
                        source.CopyTo(target);
                }

                Logger.Log($@"Backed up the installed client's settings and database to {storage.GetFullPath(backupPath)}.");

                foreach (string oldBackup in storage.GetDirectories(installed_data_backup_directory).OrderDescending().Skip(installed_data_backups_kept))
                    storage.DeleteDirectory(oldBackup);
            }
            catch (Exception e)
            {
                Logger.Error(e, @"Failed to back up the installed client's settings and database.");
            }
        }

        /// <summary>
        /// The display used before the automated instance moved to the second monitor.
        /// Restored on exit, as the display is stored in the framework config shared with the user's own client.
        /// </summary>
        private Display? displayBeforeAutomation;

        protected override BatteryInfo CreateBatteryInfo() => FrameworkEnvironment.UseSDL3 ? new SDL3BatteryInfo() : new SDL2BatteryInfo();

        protected override void Dispose(bool isDisposing)
        {
            if (displayBeforeAutomation != null && Host?.Window != null)
                Host.Window.CurrentDisplayBindable.Value = displayBeforeAutomation;

            base.Dispose(isDisposing);
            osuSchemeLinkIPCChannel?.Dispose();
            archiveImportIPCChannel?.Dispose();
        }
    }
}
