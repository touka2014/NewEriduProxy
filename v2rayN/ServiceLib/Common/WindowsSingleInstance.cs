using System.IO.MemoryMappedFiles;

namespace ServiceLib.Common;

[SupportedOSPlatform("windows")]
public static class WindowsSingleInstance
{
    // Keep the PID available for as long as this instance can receive activations.
    private static MemoryMappedFile? _owner;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    public static EventWaitHandle? StartOrActivate(bool restarting)
    {
        var name = Utils.GetMd5(Utils.GetExePath().ToUpperInvariant());
        EventWaitHandle signal;
        bool first;
        try
        {
            signal = new EventWaitHandle(false, EventResetMode.AutoReset, name, out first);
        }
        catch (UnauthorizedAccessException)
        {
            // An elevated instance owns the activation event.
            return null;
        }
        var ownerName = name + ".Owner";
        if (first || restarting)
        {
            _owner = MemoryMappedFile.CreateOrOpen(ownerName, sizeof(int));
            using var view = _owner.CreateViewAccessor(0, sizeof(int));
            view.Write(0, Environment.ProcessId);
            return signal;
        }

        try
        {
            using var owner = MemoryMappedFile.OpenExisting(ownerName, MemoryMappedFileRights.Read);
            using var view = owner.CreateViewAccessor(0, sizeof(int), MemoryMappedFileAccess.Read);
            var processId = view.ReadInt32(0);
            if (processId > 0)
            {
                AllowSetForegroundWindow(processId);
            }
        }
        catch (FileNotFoundException)
        {
            // A concurrent first launch may still be publishing its PID.
        }
        catch (UnauthorizedAccessException)
        {
            // The running window may belong to an elevated instance.
        }

        signal.Set();
        signal.Dispose();
        return null;
    }
}
