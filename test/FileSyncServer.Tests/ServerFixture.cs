using System.Diagnostics;

using FileSyncServer;
using FileSyncServer.Tests;

namespace FileSyncServer.Tests
{
public class ServerFixture : IDisposable
{
    public Process ServerProcess { get; private set; }
    public ServerFixture()
    {
        if (!OperatingSystem.IsWindows())
        {
            // RemoteWebViewService.exe is a Windows publish. The tests that use this fixture are skipped.
            ServerProcess = null!;
            return;
        }

        ServerProcess = Utilities.StartServer();
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows() && ServerProcess is not null)
        {
            if (!ServerProcess.HasExited)
            {
                ServerProcess.Kill();
                ServerProcess.WaitForExit();
            }
            ServerProcess.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}
}
