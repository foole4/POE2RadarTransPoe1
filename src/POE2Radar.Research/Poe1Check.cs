using System.Diagnostics;
using POE2Radar.Core;

namespace POE2Radar.Research;

internal static class Poe1Check
{
    public static int Run()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Console.Error.WriteLine("PoE1 diagnostics require Windows x64.");
            return 2;
        }

        Console.WriteLine("Enter a PoE1 zone, open the map (Tab), then press Enter here.");
        if (Console.ReadLine() is null) return 2;
        string[] names = ["PathOfExile", "PathOfExileSteam", "PathOfExile_x64",
            "PathOfExile_x64Steam", "PathOfExile_KG", "PathOfExileEGS"];
        var clients = new Dictionary<int, string>();
        foreach (var name in names)
        foreach (var candidate in Process.GetProcessesByName(name))
        using (candidate)
        {
            try
            {
                if (candidate.MainModule?.FileName is not { } path) continue;
                Console.WriteLine($"{candidate.Id}  {path}  [{candidate.MainWindowTitle}]");
                clients[candidate.Id] = path;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Console.WriteLine($"Cannot inspect PID {candidate.Id}: {ex.Message}");
            }
        }
        if (clients.Count == 0)
        {
            Console.WriteLine("No accessible client found. Check the game and access rights.");
            return 2;
        }
        Console.Write("Verify the path! Enter the PoE1 PID only (blank cancels): ");
        if (!int.TryParse(Console.ReadLine(), out var pid) || !clients.TryGetValue(pid, out var selected))
            return 2;

        Directory.CreateDirectory("tmp");
        var log = Path.GetFullPath($"tmp/poe1-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log");
        Console.WriteLine($"Read-only scan. Please stay in the zone. Report: {log}");
        var terminal = Console.Out;
        using var report = new StreamWriter(log) { AutoFlush = true };
        try
        {
            Console.SetOut(report);
            using var game = ProcessHandle.AttachToProcess(pid);
            if (game is null || !string.Equals(game.ModulePath, selected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Client changed or exited. Restart the check.");
            Console.WriteLine($"PoE1 candidate: {game.ProcessName} PID {pid}, version {FileVersionInfo.GetVersionInfo(selected).FileVersion}");
            Console.WriteLine($"Module base 0x{game.MainModuleBase:X}, size 0x{game.MainModuleSize:X}");
            var reader = new MemoryReader(game);
            int recovery = Recovery.Run(game, reader, deep: false, rootOnly: false);
            Console.WriteLine($"Recovery exit: {recovery}. Candidates are not applied automatically.");
            Console.WriteLine("Checking the current PoE2 reader independently:");
            int smoke = RecoveryVerify.Smoke(game, reader, coreOnly: false);
            if (smoke == 0) RecoveryVerify.Run(game, reader);
            var result = smoke == 0 ? "Sample passed. Compare area and player data with the game."
                : "Current PoE2 layout not confirmed. Review the recovery report.";
            Console.WriteLine(result);
            terminal.WriteLine(result);
            return smoke;
        }
        catch (Exception ex)
        {
            report.WriteLine(ex);
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        finally { Console.SetOut(terminal); }
    }
}
