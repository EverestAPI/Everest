using System;
using System.Collections.ObjectModel;
using System.IO;

namespace MiniInstaller;

public static class Globals {
    public static readonly ReadOnlyCollection<string> WindowsNativeLibFileNames = Array.AsReadOnly([
        "fmod.dll", "fmodstudio.dll", "steam_api64.dll", "FNA3D.dll", "SDL3.dll"
    ]);
    
    public static readonly ReadOnlyCollection<string> EverestSystemLibs = Array.AsReadOnly([
        "System.Drawing.Common.dll", "System.Security.Permissions.dll", "System.Windows.Extensions.dll"
    ]);
    
    public static string PathUpdate;
    public static string PathGame;
    public static string PathOSXExecDir;
    public static string PathCelesteDLL;
    public static string PathEverestLib;
    public static string PathOrig;
    public static string PathLog;
    public static string PathTmp;
    public static string PathMiniInstallerWorkspace;
    public static string PathApphost;

    public static bool SetupPaths() {
        PathGame = Directory.GetCurrentDirectory();
        Console.WriteLine(PathGame);
        PathMiniInstallerWorkspace = Path.Combine(PathGame, "MiniInstallerWorkspace");

        if (Path.GetFileName(PathGame) == "everest-update" && File.Exists(Path.Combine(Path.GetDirectoryName(PathGame), "Celeste.dll"))) {
            // We're updating Everest via the in-game installler.
            PathUpdate = PathGame;
            PathGame = Path.GetDirectoryName(PathUpdate);
        }

        PathCelesteDLL = Path.Combine(PathGame, "Celeste.dll");
        if (!File.Exists(PathCelesteDLL)) {
            Logger.LogErr("Celeste.dll not found!");
            Logger.LogErr("Did you extract the .zip into the same place as Celeste?");
            return false;
        }

        // Here lies a reminder that patching into Everest.exe only caused confusion and issues.
        // RIP Everest.exe 2019 - 2020
        // PathEverestExe = PathCelesteExe;
        PathEverestLib = Path.Combine(Path.GetDirectoryName(PathCelesteDLL), "everest-lib");

        PathOrig = Path.Combine(PathGame, "orig");
        PathLog = Path.Combine(PathGame, "miniinstaller-log.txt");

        if (!Directory.Exists(Path.Combine(PathGame, "Mods"))) {
            Logger.LogLine("Creating Mods directory");
            Directory.CreateDirectory(Path.Combine(PathGame, "Mods"));
        }

        // Can't check for platform as some people could be running MiniInstaller via wine.
        // TODO: Is this still needed?
        if (PathGame.Replace(Path.DirectorySeparatorChar, '/').Trim('/').EndsWith(".app/Contents/Resources")) {
            PathOSXExecDir = Path.Combine(Path.GetDirectoryName(PathGame), "MacOS");
            if (!Directory.Exists(PathOSXExecDir)) PathOSXExecDir = null;
        }

        PathTmp = Directory.CreateTempSubdirectory("Everest_MiniInstaller").FullName;

        return true;
    }

    public enum InstallPlatform {
        Windows, Linux, MacOS
    }

    public static InstallPlatform Platform;
    public static void DetermineInstallPlatform() {
        if (Environment.GetEnvironmentVariable("MINIINSTALLER_PLATFORM") is string platformEnv && !string.IsNullOrEmpty(platformEnv))
            Platform = Enum.Parse<InstallPlatform>(platformEnv, true);
        else {
            // We can't use RuntimeInformation because of wine
            if (PathOSXExecDir != null)
                Platform = InstallPlatform.MacOS;
            else if (File.Exists(Path.ChangeExtension(PathCelesteDLL, null)))
                Platform = InstallPlatform.Linux;
            else
                Platform = InstallPlatform.Windows;
        }

        // TODO: Move this assigment to SetupPaths
        PathApphost = Platform switch {
            InstallPlatform.Windows => Path.ChangeExtension(PathCelesteDLL, ".exe"),
            InstallPlatform.Linux or InstallPlatform.MacOS => Path.ChangeExtension(PathCelesteDLL, null),
            _ => throw new ArgumentOutOfRangeException()
        };

        Logger.LogLine($"Determined install platform: {Platform}");
    }
}
