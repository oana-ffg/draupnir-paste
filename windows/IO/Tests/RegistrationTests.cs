using System;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

// The pure parts of the CLI PATH entry and "Start with Windows"; the registry calls run on Windows only.
internal static class RegistrationTests
{
    private const string Folder = @"C:\Users\Someone\AppData\Local\Draupnir.Paste\current";

    internal static void Run()
    {
        PathEntries();
        Startup();
    }

    // Stands in for Environment.ExpandEnvironmentVariables with a fixed environment.
    private static string Expand(string value) =>
        value.Replace("%LOCALAPPDATA%", @"C:\Users\Someone\AppData\Local", StringComparison.OrdinalIgnoreCase);

    private static void PathEntries()
    {
        Check(PathList.Add(null, Folder, Expand) == Folder, "a missing PATH becomes the folder");
        Check(PathList.Add("", Folder, Expand) == Folder, "an empty PATH becomes the folder");
        Check(PathList.Add(@"%USERPROFILE%\bin", Folder, Expand) == @"%USERPROFILE%\bin;" + Folder, "other entries keep their variables");
        Check(PathList.Add(@"C:\tools;", Folder, Expand) == @"C:\tools;" + Folder, "a trailing separator is reused");
        foreach (var listed in new[] { Folder, Folder.ToUpperInvariant(), Folder + @"\", $"\"{Folder}\"", @"%LocalAppData%\Draupnir.Paste\current", $" {Folder} " })
            Check(PathList.Add(@"C:\tools;" + listed, Folder, Expand) == null, $"adding is idempotent for “{listed}”");

        const string other = @"C:\tools;%USERPROFILE%\bin;;D:\x";
        Check(PathList.Remove(other, Folder, Expand) == null, "removing an absent folder changes nothing");
        Check(PathList.Remove(@"C:\tools;" + Folder + @";%USERPROFILE%\bin;;D:\x", Folder, Expand) == other, "removal keeps the rest verbatim");
        Check(PathList.Remove(@"%LOCALAPPDATA%\Draupnir.Paste\current\;C:\tools;" + Folder.ToLowerInvariant(), Folder, Expand) == null,
            "a user's equivalent spellings are preserved");
        Check(PathList.Remove(Folder + ";" + Folder, Folder, Expand) == null, "ambiguous duplicate entries stay");
        Check(!PathList.Contains(@"%LOCALAPPDATA%\Draupnir.Paste\current", Folder, value => value), "REG_SZ stays literal");
        Check(!PathList.Contains("\"x;" + Folder + ";y\"", Folder, Expand), "a quoted fragment is not its own entry");
        try { PathList.Add(null, Folder + ";bad", Expand); throw new Exception("Unrepresentable folder admitted"); }
        catch (InvalidOperationException) { Check(!Folder.Contains(';'), "reject the delimiter"); }
        Check(PathList.Remove(@"C:\tools;" + Folder, Folder, Expand, trailing: true) == @"C:\tools;", "restore trailing separator");
        Check(PathList.Remove(Folder, Folder, Expand) == "", "removing the only entry leaves nothing");
        Check(!PathList.Contains(@"C:\Users\Someone\AppData\Local\Draupnir.Paste", Folder, Expand), "a parent folder is not the folder");
        Check(!PathList.Contains(Folder + "2", Folder, Expand), "a longer name is not the folder");
        Check(!PathList.Contains(";;", Folder, Expand), "empty entries match nothing");
        Check(PathList.Contains(@"C:\", @"C:\", Expand) && !PathList.Contains(@"C:", @"C:\", Expand), "a drive root keeps its backslash");
    }

    private static void Startup()
    {
        const string exe = Folder + @"\Draupnir.Paste.exe";
        string command = StartWithWindows.Command(exe);
        Check(command == $"\"{exe}\"", "the Run value is the quoted path");
        Check(StartWithWindows.State(null, null, exe) == StartupState.Off, "no Run value is off");
        Check(StartWithWindows.State(command, null, exe) == StartupState.On, "this copy's Run value is on");
        Check(StartWithWindows.State(exe.ToUpperInvariant(), null, exe) == StartupState.On, "paths compare without letter case or quotes");
        Check(StartWithWindows.State(@"""D:\Portable\Draupnir.Paste.exe""", null, exe) == StartupState.OtherCopy, "another copy's value");
        Check(StartWithWindows.State(new byte[] { 1 }, null, exe) == StartupState.Unknown, "preserve a binary Run value");
        foreach (byte flag in new byte[] { 0x02, 0x06 })
            Check(StartWithWindows.State(command, Approval(flag), exe) == StartupState.On, $"Task Manager flag {flag:x2} leaves it on");
        foreach (byte flag in new byte[] { 0x03, 0x07 })
            Check(StartWithWindows.State(command, Approval(flag), exe) == StartupState.DisabledInTaskManager, $"Task Manager flag {flag:x2} turns it off");
        Check(StartWithWindows.State(command, Array.Empty<byte>(), exe) == StartupState.Unknown, "unknown Task Manager layout");
        Check(StartWithWindows.State(command, Approval(0x09), exe) == StartupState.Unknown, "unknown Task Manager flag");
        Check(StartWithWindows.State(@"""D:\Portable\Draupnir.Paste.exe""", Approval(0x03), exe) == StartupState.OtherCopy,
            "Task Manager's switch only matters for this copy");
    }

    private static byte[] Approval(byte flag)
    {
        var value = new byte[12];
        value[0] = flag;
        return value;
    }
}
