using Microsoft.NET.HostModel.AppHost;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MiniInstaller;

public static class LibAndDepHandling {
    public static void SetupNativeLibs() {
        List<string> libSrcs; // Later entries take priority
        string libDstDir;

        switch (Globals.Platform) {
            case Globals.InstallPlatform.Windows: {
                // Setup Windows native libs
                libSrcs = [Path.Combine(Globals.PathEverestLib, "lib-win-x64"), Path.Combine(Globals.PathGame, "runtimes", "win-x64", "native")];
                foreach (string libFile in Globals.WindowsNativeLibFileNames) {
                    libSrcs.Add(Path.Combine(Globals.PathOrig, libFile));
                }
                libDstDir = Path.Combine(Globals.PathGame, "lib-win-x64");
            } break;
            case Globals.InstallPlatform.Linux: {
                // Setup Linux native libs
                libSrcs = [Path.Combine(Globals.PathOrig, "lib64"), Path.Combine(Globals.PathEverestLib, "lib-linux-x64"), Path.Combine(Globals.PathGame, "runtimes", "linux-x64", "native")];
                libDstDir = Path.Combine(Globals.PathGame, "lib-linux-x64");
                // Copy the config files from orig
                File.Copy(Path.Combine(Globals.PathOrig, "Celeste.dll.config"), "Celeste.dll.config", true);
                File.Copy(Path.Combine(Globals.PathOrig, "FNA.dll.config"), "FNA.dll.config", true);
            } break;
            case Globals.InstallPlatform.MacOS:{
                // Setup MacOS native libs
                libSrcs = [Path.Combine(Globals.PathOrig, "osx"), Path.Combine(Globals.PathEverestLib, "lib-osx"), Path.Combine(Globals.PathGame, "runtimes", "osx", "native")];
                libDstDir = Path.Combine(Globals.PathGame, "lib-osx");
                // Copy the config files from orig
                File.Copy(Path.Combine(Globals.PathOrig, "Celeste.dll.config"), "Celeste.dll.config", true);
                File.Copy(Path.Combine(Globals.PathOrig, "FNA.dll.config"), "FNA.dll.config", true);
            } break;
            default: return;
        }

        // Copy native libraries for the OS
        if (!Directory.Exists(libDstDir))
            Directory.CreateDirectory(libDstDir);

        foreach (string libSrc in libSrcs) {
            if (!Directory.Exists(libSrc) && !File.Exists(libSrc))
                continue;

            if (File.Exists(libSrc)) {
                string libDst = Path.Combine(libDstDir, Path.GetFileName(libSrc));
                Logger.LogLine($"Copying native library from {libSrc} -> {libDst}");
                File.Copy(libSrc, libDst, overwrite: true);
            } else if (Directory.Exists(libSrc)) {
                Logger.LogLine($"Copying native libraries from {libSrc} -> {libDstDir}");
                foreach (string fileSrc in Directory.GetFiles(libSrc))
                    File.Copy(fileSrc, Path.Combine(libDstDir, Path.GetRelativePath(libSrc, fileSrc)), overwrite: true);
            }
        }

        // Delete old libraries
        foreach (string libFile in Globals.WindowsNativeLibFileNames)
            File.Delete(Path.Combine(Globals.PathGame, libFile));

        foreach (string libDir in new string[] { "libaarch64", "lib64", "everest-lib64", "runtimes" }) {
            if (Directory.Exists(Path.Combine(Globals.PathGame, libDir)))
                Directory.Delete(Path.Combine(Globals.PathGame, libDir), recursive: true);
        }

        if (Globals.PathOSXExecDir != null && Path.Exists(Path.Combine(Globals.PathOSXExecDir, "osx")))
            Directory.Delete(Path.Combine(Globals.PathOSXExecDir, "osx"), recursive: true);
        
        // Finally make EverestSplash executable
        if (Globals.Platform is Globals.InstallPlatform.Linux or Globals.InstallPlatform.MacOS) {
            string splashTarget = Globals.Platform switch {
                Globals.InstallPlatform.Linux => "EverestSplash-linux",
                Globals.InstallPlatform.MacOS => "EverestSplash-osx",
                _ => throw new InvalidOperationException(),
            };
            // Permission flags may get overwritten in the packaging process
            Process chmodProc =
                Process.Start(new ProcessStartInfo("chmod", $"u+x \"EverestSplash/{splashTarget}\""));
            chmodProc?.WaitForExit();
            if (chmodProc?.ExitCode != 0) Logger.LogLine("Failed to set EverestSplash executable flag");
        }

    }

    public static void CopyControllerDB() {
        File.Copy(Path.Combine(Globals.PathEverestLib, "gamecontrollerdb.txt"), Path.Combine(Globals.PathGame, "gamecontrollerdb.txt"), overwrite: true);
        Logger.LogLine("Copied gamecontrollerdb.txt");
    }

    public static void CreateRuntimeConfigFiles(string execAsm, string[] manualDeps = null) {
        manualDeps ??= Array.Empty<string>();

        Logger.LogLine($"Creating .NET runtime configuration files for {execAsm}");

        //Determine current .NET version
        string frameworkName = Assembly.GetExecutingAssembly().GetCustomAttribute<TargetFrameworkAttribute>().FrameworkName;
        if(!frameworkName.StartsWith(".NETCoreApp,Version=v"))
            throw new Exception($"Invalid target framework name! - '{frameworkName}'");

        string netVer = frameworkName.Substring(".NETCoreApp,Version=v".Length);
        if(!Regex.IsMatch(netVer, @"\d+\.\d+"))
            throw new Exception($"Invalid target .NET version! - '{netVer}'");

        //.runtimeconfig.json
        using (FileStream fs = File.OpenWrite(Path.ChangeExtension(execAsm, ".runtimeconfig.json")))
        using (Utf8JsonWriter writer = new Utf8JsonWriter(fs, new JsonWriterOptions() { Indented = true })) {
            writer.WriteStartObject();
            writer.WriteStartObject("runtimeOptions");
            writer.WriteString("tfm", $"net{netVer}");
            writer.WriteStartObject("framework");
            writer.WriteString("name", "Microsoft.NETCore.App");
            writer.WriteString("version", $"{netVer}.0");
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        //.deps.json
        Dictionary<string, Dictionary<string, Version>> asms = new Dictionary<string, Dictionary<string, Version>>();

        void DiscoverAssemblies(string asm) {
            if(asms.ContainsKey(asm))
                return;

            Dictionary<string, Version> deps = MiscUtil.GetPEAssemblyReferences(asm);
            asms.Add(asm, deps);

            foreach((string dep, Version _) in deps) {
                string depPath = Path.Combine(Path.GetDirectoryName(asm), $"{dep}.dll");
                if (File.Exists(depPath))
                    DiscoverAssemblies(depPath);
            }
        }
        DiscoverAssemblies(execAsm);
        foreach (string dep in manualDeps)
            DiscoverAssemblies(dep);

        using (FileStream fs = File.OpenWrite(Path.ChangeExtension(execAsm, ".deps.json")))
        using (Utf8JsonWriter writer = new Utf8JsonWriter(fs, new JsonWriterOptions() { Indented = true })) {
            writer.WriteStartObject();

            writer.WriteStartObject("runtimeTarget");
            writer.WriteString("name", frameworkName);
            writer.WriteString("signature", "");
            writer.WriteEndObject();

            writer.WriteStartObject("compilationOptions");
            writer.WriteEndObject();

            writer.WriteStartObject("targets");
            writer.WriteStartObject(frameworkName);
            foreach ((string asmPath, Dictionary<string, Version> asmDeps) in asms) {
                writer.WriteStartObject($"{Path.GetFileNameWithoutExtension(asmPath)}/{MiscUtil.GetPEAssemblyVersion(asmPath)}");

                writer.WriteStartObject("runtime");
                writer.WriteStartObject(Path.GetFileName(asmPath));
                writer.WriteEndObject();
                writer.WriteEndObject();

                if (asmDeps.Count > 0) {
                    writer.WriteStartObject("dependencies");
                    foreach (var dep in asmDeps)
                        writer.WriteString(dep.Key, dep.Value.ToString());
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }
            writer.WriteEndObject();
            writer.WriteEndObject();

            writer.WriteStartObject("libraries");
            foreach ((string asmPath, Dictionary<string, Version> asmDeps) in asms) {
                writer.WriteStartObject($"{Path.GetFileNameWithoutExtension(asmPath)}/{MiscUtil.GetPEAssemblyVersion(asmPath)}");
                writer.WriteString("type", (asmPath == execAsm) ? "project" : "reference");
                writer.WriteBoolean("servicable", false);
                writer.WriteString("sha512", string.Empty);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();

            writer.WriteEndObject();
        }
    }

    public static void SetupAppHosts(string appApphost, string appDll, string resDll = null) {
        // We only support setting copying the host resources on Windows
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            resDll = null;

        string hostsDir = Path.Combine(Globals.PathGame, "piton-apphosts");

        switch (Globals.Platform) {
            case Globals.InstallPlatform.Windows: {
                // Bind Windows apphost
                Logger.LogLine($"Binding Windows apphost {appApphost}");
                HostWriter.CreateAppHost(
                    Path.Combine(hostsDir, "win.x64.exe"),
                    appApphost, Path.GetRelativePath(Path.GetDirectoryName(appApphost), appDll),
                    assemblyToCopyResorcesFrom: resDll,
                    windowsGraphicalUserInterface: true
                );
            } break;
            case Globals.InstallPlatform.Linux:{
                // Bind Linux apphost
                Logger.LogLine($"Binding Linux apphost {appApphost}");
                HostWriter.CreateAppHost(Path.Combine(hostsDir, "linux"), appApphost, Path.GetRelativePath(Path.GetDirectoryName(appApphost), appDll));
            } break;
            case Globals.InstallPlatform.MacOS: {
                // Bind OS X apphost
                Logger.LogLine($"Binding OS X apphost {appApphost}");
                HostWriter.CreateAppHost(Path.Combine(hostsDir, "osx"), appApphost, Path.GetRelativePath(Path.GetDirectoryName(appApphost), appDll));

                File.Delete(Path.Combine(Globals.PathOSXExecDir, Path.GetFileName(appApphost)));
                File.CreateSymbolicLink(Path.Combine(Globals.PathOSXExecDir, Path.GetFileName(appApphost)),
                                         Path.GetRelativePath(Globals.PathOSXExecDir, appApphost));
            } break;
        }
    }
}
