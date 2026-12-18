using System.Net;
using System.Net.Sockets;

namespace Vortex.AI;

public static class PortFinder
{
    /// <summary>Свободный порт на этом компьютере: просим систему выдать любой и сразу отпускаем.</summary>
    public static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}