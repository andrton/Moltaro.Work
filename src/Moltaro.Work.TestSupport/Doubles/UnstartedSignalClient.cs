using System.Net;
using System.Security.Cryptography;
using Moltaro.Signals;

namespace Moltaro.Work.TestSupport.Doubles;

// The signal client of a process that could not wake: a SignalClient of a host on the loopback address that is never
// started, so it never connects, and each of its sets completes at once with Unavailable and reaches no host, then or
// later. The test disposes it.
public static class UnstartedSignalClient
{
    public static SignalClient Create()
    {
        var options = new SignalClientOptions
        {
            HostEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            Token = RandomNumberGenerator.GetHexString(32),
        };

        return new SignalClient(options);
    }
}
