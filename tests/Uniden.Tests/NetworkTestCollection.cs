namespace Uniden.Tests;

/// <summary>
/// Tests that open real loopback sockets (web server, RTSP client) run one class at a time.
/// The RTSP "refused connection" test frees a port and expects nobody to be on it, and two
/// intermittent web-server test failures were seen with these classes running in parallel.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NetworkTestCollection
{
    public const string Name = "Loopback sockets";
}
