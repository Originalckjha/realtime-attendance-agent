using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RealtimeAttendanceAgent.Tests
{
    /// <summary>
    /// The agent finds the machine when its address changes: which addresses it searches, which device it takes, and
    /// that probing finds what accepts a connection.
    /// </summary>
    [TestClass]
    public class MachineNetworkTests
    {
        // ------------------------------------------------------------------ which addresses are searched

        [TestMethod]
        public void An_office_network_is_searched_whole_except_this_pc()
        {
            List<IPAddress> hosts = MachineNetwork.HostsToSearch(new[] { Net("192.168.10.26", 24) }, IPAddress.Parse("192.168.10.35"));

            Assert.AreEqual(253, hosts.Count);
            CollectionAssert.Contains(hosts, IPAddress.Parse("192.168.10.1"));
            CollectionAssert.Contains(hosts, IPAddress.Parse("192.168.10.201"));
            CollectionAssert.Contains(hosts, IPAddress.Parse("192.168.10.35"), "the saved address is searched too (on Realtime's default port)");
            CollectionAssert.Contains(hosts, IPAddress.Parse("192.168.10.254"));
            CollectionAssert.DoesNotContain(hosts, IPAddress.Parse("192.168.10.26"), "this PC");
            CollectionAssert.DoesNotContain(hosts, IPAddress.Parse("192.168.10.0"), "the network address");
            CollectionAssert.DoesNotContain(hosts, IPAddress.Parse("192.168.10.255"), "the broadcast address");
        }

        [TestMethod]
        public void A_large_network_is_searched_around_this_pc_and_around_the_saved_address()
        {
            List<IPAddress> hosts = MachineNetwork.HostsToSearch(new[] { Net("10.0.5.7", 16) }, IPAddress.Parse("10.0.9.20"));

            Assert.AreEqual(254 + 254 - 1, hosts.Count);
            Assert.IsTrue(hosts.All(h => h.ToString().StartsWith("10.0.5.", StringComparison.Ordinal) || h.ToString().StartsWith("10.0.9.", StringComparison.Ordinal)));
            CollectionAssert.Contains(hosts, IPAddress.Parse("10.0.9.20"));
            CollectionAssert.DoesNotContain(hosts, IPAddress.Parse("10.0.5.7"));
        }

        [TestMethod]
        public void A_saved_address_outside_this_pcs_network_is_not_searched()
        {
            List<IPAddress> hosts = MachineNetwork.HostsToSearch(new[] { Net("192.168.10.26", 24) }, IPAddress.Parse("10.1.1.5"));

            Assert.AreEqual(253, hosts.Count);
            Assert.IsFalse(hosts.Any(h => h.ToString().StartsWith("10.", StringComparison.Ordinal)));
        }

        [TestMethod]
        public void A_small_network_is_searched_within_its_limits()
        {
            List<IPAddress> hosts = MachineNetwork.HostsToSearch(new[] { Net("192.168.50.10", 28) }, null);

            CollectionAssert.AreEqual(
                new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 11, 12, 13, 14 }.Select(n => IPAddress.Parse("192.168.50." + n)).ToList(),
                hosts);
        }

        [TestMethod]
        public void Loopback_link_local_and_point_to_point_addresses_are_not_searched()
        {
            List<IPAddress> hosts = MachineNetwork.HostsToSearch(new[]
            {
                Net("127.0.0.1", 8), Net("169.254.117.102", 16), Net("10.20.30.40", 31), Net("10.20.30.41", 32)
            }, IPAddress.Parse("169.254.1.1"));

            Assert.AreEqual(0, hosts.Count);
            Assert.AreEqual("no addresses", MachineNetwork.Describe(hosts));
        }

        [TestMethod]
        public void Two_adapters_on_the_same_network_search_it_once()
        {
            List<IPAddress> hosts = MachineNetwork.HostsToSearch(new[] { Net("192.168.10.26", 24), Net("192.168.10.27", 24) }, null);

            Assert.AreEqual(252, hosts.Count, "254 addresses minus the PC's Ethernet and Wi-Fi addresses");
            Assert.AreEqual(hosts.Count, hosts.Distinct().Count());
            Assert.AreEqual("192.168.10.1-254", MachineNetwork.Describe(hosts));
        }

        [TestMethod]
        public void The_saved_port_is_tried_first_then_realtimes_default()
        {
            CollectionAssert.AreEqual(new[] { 5010, 5005 }, MachineNetwork.PortsToTry(5010));
            CollectionAssert.AreEqual(new[] { 5005 }, MachineNetwork.PortsToTry(5005));
        }

        // ------------------------------------------------------------------ which device is the machine

        [TestMethod]
        public void The_machine_is_the_device_with_its_serial_number()
        {
            var answered = new[]
            {
                new MachineCandidate("192.168.10.9", 5010, "RSS2025OTHER"),
                new MachineCandidate("192.168.10.8", 5010, "RSS2025TEST0001")
            };

            MachineCandidate machine = MachineNetwork.Choose(answered, "rss2025test0001");

            Assert.IsNotNull(machine);
            Assert.AreEqual("192.168.10.8:5010", machine.Address);
        }

        [TestMethod]
        public void Another_machine_is_never_taken_for_the_saved_one()
        {
            var answered = new[] { new MachineCandidate("192.168.10.9", 5010, "RSS2025OTHER") };

            Assert.IsNull(MachineNetwork.Choose(answered, "RSS2025TEST0001"));
        }

        [TestMethod]
        public void Without_a_saved_serial_number_only_a_single_machine_is_taken()
        {
            var one = new[] { new MachineCandidate("192.168.10.8", 5010, "RSS2025TEST0001") };
            var two = new[] { one[0], new MachineCandidate("192.168.10.9", 5010, "RSS2025OTHER") };

            Assert.AreEqual("192.168.10.8", MachineNetwork.Choose(one, null).Ip);
            Assert.IsNull(MachineNetwork.Choose(two, null), "two machines: the agent does not guess");
        }

        [TestMethod]
        public void A_device_without_a_serial_number_is_never_taken()
        {
            var answered = new[] { new MachineCandidate("192.168.10.8", 5010, null), new MachineCandidate("192.168.10.9", 5010, " ") };

            Assert.IsNull(MachineNetwork.Choose(answered, null));
            Assert.IsNull(MachineNetwork.Choose(answered, "RSS2025TEST0001"));
        }

        [TestMethod]
        public void Serial_numbers_are_cleaned_and_a_machine_without_one_is_named_by_its_address()
        {
            Assert.AreEqual("RSS2025TEST0001", MachineReader.CleanSerial("  RSS2025TEST0001\0 "));
            Assert.AreEqual("AB-12.x_9", MachineReader.CleanSerial("AB-12.x_9"));
            Assert.IsNull(MachineReader.CleanSerial("--"), "a serial number starts with a letter or digit");
            Assert.IsNull(MachineReader.CleanSerial(null));
            Assert.AreEqual(40, MachineReader.CleanSerial(new string('A', 60)).Length);
            Assert.AreEqual("MACHINE-192.168.10.201", MachineReader.AddressName("192.168.10.201"));
        }

        // ------------------------------------------------------------------ probing

        [TestMethod]
        public void Probing_finds_the_ports_that_accept_a_connection()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var open = (IPEndPoint)listener.LocalEndpoint;
                var closed = new IPEndPoint(IPAddress.Loopback, FreePort());

                List<IPEndPoint> found = MachineNetwork.ProbeAsync(new[] { closed, open }, TimeSpan.FromSeconds(2), 8).GetAwaiter().GetResult();

                Assert.AreEqual(1, found.Count);
                Assert.AreEqual(open.Port, found[0].Port);
                Assert.IsTrue(MachineNetwork.PortAnswers("127.0.0.1", open.Port, TimeSpan.FromSeconds(2)));
                Assert.IsFalse(MachineNetwork.PortAnswers("127.0.0.1", closed.Port, TimeSpan.FromSeconds(2)));
            }
            finally
            {
                listener.Stop();
            }
        }

        // ------------------------------------------------------------------ helpers

        private static LocalNetwork Net(string address, int prefixLength)
        {
            return new LocalNetwork(IPAddress.Parse(address), prefixLength);
        }

        private static int FreePort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }
    }
}
