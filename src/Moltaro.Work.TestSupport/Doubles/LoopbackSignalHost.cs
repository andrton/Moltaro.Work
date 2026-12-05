using System.Net;
using System.Security.Cryptography;
using Moltaro.Signals;

namespace Moltaro.Work.TestSupport.Doubles;

// The signal host of the tests: an in-process host on a free port of the loopback address, with a token made for this
// run. Create gives the ISignals of a client in the tests of the core and in the conformance suite; its in-process
// ISignals works without Start, so it opens no socket, and the test disposes it. A test of waiting gives the host the
// FakeClock it gives the client, so that the deadlines of the waits are compared with the clock the test moves, as the
// constructor of WorkClient requires; without one the host runs on the system clock. Configure gives the same options
// to a host that a test registers with AddSignalHost of Moltaro.Signals.Hosting.
public static class LoopbackSignalHost
{
    public static SignalHost Create(TimeProvider? timeProvider = null)
    {
        var options = new SignalHostOptions();
        Configure(options);

        if (timeProvider is not null)
        {
            options.TimeProvider = timeProvider;
        }

        return new SignalHost(options);
    }

    public static void Configure(SignalHostOptions options)
    {
        options.ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
        options.Token = RandomNumberGenerator.GetHexString(32);
    }
}
