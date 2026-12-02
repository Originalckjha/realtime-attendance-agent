using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

// Finding the attendance machine when its address changes. Needs neither Realtime's library nor the network for the
// tests: everything but LocalNetworks, PortAnswers and ProbeAsync works on the addresses it is given.
namespace RealtimeAttendanceAgent
{
    /// <summary>An IPv4 address of this PC and the length of its network prefix (24 for 255.255.255.0).</summary>
    internal sealed class LocalNetwork
    {
        public LocalNetwork(IPAddress address, int prefixLength)
        {
            Address = address;
            PrefixLength = prefixLength;
        }

        public IPAddress Address { get; }
        public int PrefixLength { get; }

        public override string ToString()
        {
            return Address + "/" + PrefixLength;
        }
    }

    /// <summary>A device that accepted the attendance machine's connection while the agent looked for the machine.</summary>
    internal sealed class MachineCandidate
    {
        public MachineCandidate(string ip, int port, string serial)
        {
            Ip = ip;
            Port = port;
            Serial = serial;
        }

        public string Ip { get; }
        public int Port { get; }

        /// <summary>The serial number it reported, or null when it reported none.</summary>
        public string Serial { get; }

        public string Address
        {
            get { return Ip + ":" + Port; }
        }
    }

    /// <summary>
    /// Looking for the attendance machine on this PC's network. A router may give the machine a new address after a
    /// power cut, and the agent would then knock at the old one for ever. Only this PC's own network is searched, and
    /// only on the machine's port (and Realtime's default port): one TCP connection attempt per address, closed at once.
    /// Which device is the machine is decided by its serial number (see <see cref="Choose"/>).
    /// </summary>
    internal static class MachineNetwork
    {
        /// <summary>Realtime's factory-set communication port, also tried in case the machine's settings were reset.</summary>
        public const int DefaultPort = 5005;

        /// <summary>At most this many blocks of 254 addresses are searched (one for an ordinary office network).</summary>
        public const int MaxBlocks = 4;

        /// <summary>This PC's IPv4 addresses on networks that are up.</summary>
        public static List<LocalNetwork> LocalNetworks()
        {
            var networks = new List<LocalNetwork>();
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                foreach (UnicastIPAddressInformation unicast in nic.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        networks.Add(new LocalNetwork(unicast.Address, unicast.PrefixLength));
                    }
                }
            }
            return networks;
        }

        /// <summary>
        /// The addresses to search: all of this PC's network when it has 254 addresses or fewer; on a larger network, the
        /// block of 254 around this PC and the block around the machine's saved address (when that is on the same
        /// network). Loopback, link-local (169.254.x.x) and this PC's own addresses are left out.
        /// </summary>
        public static List<IPAddress> HostsToSearch(IEnumerable<LocalNetwork> networks, IPAddress savedAddress)
        {
            List<LocalNetwork> usable = networks.Where(IsSearchable).ToList();
            var own = new HashSet<uint>(usable.Select(n => ToNumber(n.Address)));

            var blocks = new List<KeyValuePair<uint, uint>>();   // first and last address of each block
            foreach (LocalNetwork network in usable)
            {
                uint address = ToNumber(network.Address);
                uint mask = Mask(network.PrefixLength);
                if (network.PrefixLength >= 24)
                {
                    AddBlock(blocks, (address & mask) + 1, (address | ~mask) - 1);
                    continue;
                }

                AddBlock(blocks, (address & 0xFFFFFF00u) + 1, (address & 0xFFFFFF00u) + 254);
                if (savedAddress != null && savedAddress.AddressFamily == AddressFamily.InterNetwork)
                {
                    uint saved = ToNumber(savedAddress);
                    if ((saved & mask) == (address & mask)) AddBlock(blocks, (saved & 0xFFFFFF00u) + 1, (saved & 0xFFFFFF00u) + 254);
                }
            }

            var hosts = new List<IPAddress>();
            var seen = new HashSet<uint>();
            foreach (KeyValuePair<uint, uint> block in blocks.Take(MaxBlocks))
            {
                for (ulong host = block.Key; host <= block.Value; host++)
                {
                    uint number = (uint)host;
                    if (!own.Contains(number) && seen.Add(number)) hosts.Add(FromNumber(number));
                }
            }
            return hosts;
        }

        /// <summary>The saved port first, then Realtime's default port.</summary>
        public static int[] PortsToTry(int savedPort)
        {
            return savedPort == DefaultPort ? new[] { savedPort } : new[] { savedPort, DefaultPort };
        }

        /// <summary>
        /// Which of the devices that answered is the machine: the one with the serial number the agent saw last time.
        /// When the agent has not seen a serial number yet, the only device that reports one; when several do, none
        /// (rather than guess). A device without a serial number is never taken: nothing proves it is the machine.
        /// </summary>
        public static MachineCandidate Choose(IEnumerable<MachineCandidate> answered, string expectedSerial)
        {
            List<MachineCandidate> withSerial = answered.Where(c => !string.IsNullOrWhiteSpace(c.Serial)).ToList();
            if (!string.IsNullOrWhiteSpace(expectedSerial))
            {
                string expected = expectedSerial.Trim();
                return withSerial.FirstOrDefault(c => string.Equals(c.Serial.Trim(), expected, StringComparison.OrdinalIgnoreCase));
            }
            return withSerial.Count == 1 ? withSerial[0] : null;
        }

        /// <summary>True when something accepts a TCP connection at the address within the time limit (closed at once).</summary>
        public static bool PortAnswers(string host, int port, TimeSpan timeout)
        {
            IPAddress ip;
            EndPoint endpoint = IPAddress.TryParse(host, out ip) ? new IPEndPoint(ip, port) : new DnsEndPoint(host, port);
            return TryConnectAsync(endpoint, timeout).GetAwaiter().GetResult();
        }

        /// <summary>The endpoints that accept a TCP connection, in the order given; at most <paramref name="parallel"/> at a time.</summary>
        public static async Task<List<IPEndPoint>> ProbeAsync(IList<IPEndPoint> endpoints, TimeSpan timeout, int parallel)
        {
            var open = new bool[endpoints.Count];
            using (var gate = new SemaphoreSlim(Math.Max(1, parallel)))
            {
                await Task.WhenAll(endpoints.Select(async (endpoint, index) =>
                {
                    await gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        open[index] = await TryConnectAsync(endpoint, timeout).ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                    }
                })).ConfigureAwait(false);
            }
            return endpoints.Where((endpoint, index) => open[index]).ToList();
        }

        /// <summary>The addresses for the log: "192.168.10.1-254" (one or two blocks), otherwise their number.</summary>
        public static string Describe(IList<IPAddress> hosts)
        {
            if (hosts.Count == 0) return "no addresses";
            List<IGrouping<uint, uint>> blocks = hosts.Select(ToNumber).GroupBy(n => n & 0xFFFFFF00u).ToList();
            if (blocks.Count > 2) return hosts.Count + " addresses";
            return string.Join(", ", blocks.Select(b => FromNumber(b.Min()) + "-" + (b.Max() & 0xFFu)));
        }

        private static async Task<bool> TryConnectAsync(EndPoint endpoint, TimeSpan timeout)
        {
            using (var socket = new Socket(SocketType.Stream, ProtocolType.Tcp))
            using (var cancel = new CancellationTokenSource(timeout))
            {
                try
                {
                    await socket.ConnectAsync(endpoint, cancel.Token).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (SocketException)
                {
                    return false;
                }
            }
        }

        private static bool IsSearchable(LocalNetwork network)
        {
            if (network == null || network.Address == null || network.Address.AddressFamily != AddressFamily.InterNetwork) return false;
            if (network.PrefixLength < 8 || network.PrefixLength > 30) return false;
            byte[] bytes = network.Address.GetAddressBytes();
            if (bytes[0] == 127) return false;                       // loopback
            if (bytes[0] == 169 && bytes[1] == 254) return false;    // link-local: no DHCP answer, not the machine's network
            return true;
        }

        private static void AddBlock(List<KeyValuePair<uint, uint>> blocks, uint first, uint last)
        {
            if (first > last) return;
            var block = new KeyValuePair<uint, uint>(first, last);
            if (!blocks.Contains(block)) blocks.Add(block);
        }

        private static uint Mask(int prefixLength)
        {
            return prefixLength <= 0 ? 0u : 0xFFFFFFFFu << (32 - prefixLength);
        }

        private static uint ToNumber(IPAddress address)
        {
            byte[] b = address.GetAddressBytes();
            return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
        }

        private static IPAddress FromNumber(uint number)
        {
            return new IPAddress(new[] { (byte)(number >> 24), (byte)(number >> 16), (byte)(number >> 8), (byte)number });
        }
    }
}
