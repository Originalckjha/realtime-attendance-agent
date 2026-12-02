using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RealtimeAttendanceAgent.Tests
{
    /// <summary>
    /// Which punches the csv and webhook outputs deliver: each punch once, late punches too, nothing from a machine clock
    /// set ahead, and after a failure only what did not arrive.
    /// </summary>
    [TestClass]
    public class PunchDeliveryTests
    {
        private const string Target = "csv:D:\\ATTENDANCE\\PUNCHES.CSV";
        private const string Machine = "RSS2025TEST0001";
        private static readonly DateTime FirstFrom = new DateTime(2026, 11, 1);
        private static readonly DateTime Now = new DateTime(2026, 11, 24, 12, 0, 0);

        [TestMethod]
        public void The_first_delivery_starts_at_the_first_date()
        {
            var punches = new[] { Punches.At("4", "2026-10-31 18:59:59"), Punches.At("4", "2026-11-01 09:02:15"), Punches.At("7", "2026-11-23 10:02:00") };

            DeliveryPlan plan = PunchDelivery.Plan(punches, null, Target, Machine, null, FirstFrom, Now);

            Assert.IsTrue(plan.Restarted);
            Assert.AreEqual(FirstFrom, plan.From);
            CollectionAssert.AreEqual(new[] { "4|2026-11-01T09:02:15", "7|2026-11-23T10:02:00" }, Keys(plan.Punches));
            Assert.AreEqual(Target, plan.State.Target);
            Assert.AreEqual(Machine, plan.State.Machine);
        }

        [TestMethod]
        public void After_a_delivery_only_new_punches_are_delivered()
        {
            var punches = new List<PunchDto> { Punches.At("4", "2026-11-23 09:02:15"), Punches.At("7", "2026-11-24 10:02:00") };
            DeliveryState state = Deliver(punches, null);

            punches.Add(Punches.At("4", "2026-11-24 11:30:00"));
            DeliveryPlan plan = PunchDelivery.Plan(punches, state, Target, Machine, null, FirstFrom, Now);

            Assert.IsFalse(plan.Restarted);
            CollectionAssert.AreEqual(new[] { "4|2026-11-24T11:30:00" }, Keys(plan.Punches));
        }

        [TestMethod]
        public void A_late_punch_inside_the_window_still_arrives_once()
        {
            var punches = new List<PunchDto> { Punches.At("4", "2026-11-24 10:00:00") };
            DeliveryState state = Deliver(punches, null);

            // Stored after the delivery, with an earlier time (a machine clock set back, or a punch kept offline).
            punches.Add(Punches.At("9", "2026-11-22 09:00:00"));
            DeliveryPlan plan = PunchDelivery.Plan(punches, state, Target, Machine, null, FirstFrom, Now);
            CollectionAssert.AreEqual(new[] { "9|2026-11-22T09:00:00" }, Keys(plan.Punches));

            PunchDelivery.Record(plan.State, plan.Punches);
            Assert.AreEqual(0, PunchDelivery.Plan(punches, plan.State, Target, Machine, null, FirstFrom, Now).Punches.Count, "delivered once");
            Assert.AreEqual(new DateTime(2026, 11, 24, 10, 0, 0), plan.State.Through, "the newest punch stays the newest");
        }

        [TestMethod]
        public void Punches_delivered_long_ago_are_not_delivered_again()
        {
            List<PunchDto> month = Enumerable.Range(1, 24).Select(day => Punches.At("4", "2026-11-" + day.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + " 09:02:15")).ToList();
            DeliveryState state = Deliver(month, null);

            Assert.AreEqual(0, PunchDelivery.Plan(month, state, Target, Machine, null, FirstFrom, Now).Punches.Count);
            Assert.AreEqual(4, state.Recent.Count, "only the window before the newest punch is remembered (21 to 24 Nov)");
        }

        [TestMethod]
        public void Another_file_address_or_machine_starts_afresh()
        {
            var punches = new[] { Punches.At("4", "2026-11-23 09:02:15") };
            DeliveryState state = Deliver(punches, null);

            DeliveryPlan otherFile = PunchDelivery.Plan(punches, state, "csv:D:\\OTHER.CSV", Machine, null, FirstFrom, Now);
            DeliveryPlan otherMachine = PunchDelivery.Plan(punches, state, Target, "RSS2025OTHER", null, FirstFrom, Now);

            Assert.IsTrue(otherFile.Restarted);
            Assert.AreEqual(1, otherFile.Punches.Count);
            Assert.AreEqual("csv:D:\\OTHER.CSV", otherFile.State.Target);
            Assert.IsTrue(otherMachine.Restarted);
            Assert.AreEqual(1, otherMachine.Punches.Count);
            Assert.IsFalse(PunchDelivery.Plan(punches, state, Target, "rss2025test0001", null, FirstFrom, Now).Restarted, "the serial number in another case is the same machine");
        }

        [TestMethod]
        public void Sync_from_a_date_delivers_every_punch_from_it_again()
        {
            var punches = new[] { Punches.At("4", "2026-11-10 09:02:15"), Punches.At("4", "2026-11-20 09:02:15"), Punches.At("7", "2026-11-23 10:02:00") };
            DeliveryState state = Deliver(punches, null);

            DeliveryPlan plan = PunchDelivery.Plan(punches, state, Target, Machine, new DateTime(2026, 11, 20), FirstFrom, Now);

            CollectionAssert.AreEqual(new[] { "4|2026-11-20T09:02:15", "7|2026-11-23T10:02:00" }, Keys(plan.Punches));
            Assert.IsFalse(plan.Restarted);
        }

        [TestMethod]
        public void Punches_from_a_machine_clock_set_ahead_are_held_back_and_do_not_hide_later_ones()
        {
            var punches = new List<PunchDto> { Punches.At("4", "2026-11-24 09:02:15"), Punches.At("4", "2026-11-26 09:02:15") };

            DeliveryPlan plan = PunchDelivery.Plan(punches, null, Target, Machine, null, FirstFrom, Now);
            Assert.AreEqual(1, plan.FutureDated);
            CollectionAssert.AreEqual(new[] { "4|2026-11-24T09:02:15" }, Keys(plan.Punches));
            PunchDelivery.Record(plan.State, plan.Punches);
            Assert.AreEqual(new DateTime(2026, 11, 24, 9, 2, 15), plan.State.Through, "the punch dated ahead does not move the newest punch");

            // The clock is put right: the next punches arrive.
            punches.Add(Punches.At("7", "2026-11-24 11:00:00"));
            CollectionAssert.AreEqual(new[] { "7|2026-11-24T11:00:00" }, Keys(PunchDelivery.Plan(punches, plan.State, Target, Machine, null, FirstFrom, Now).Punches));
        }

        [TestMethod]
        public void A_punch_stored_twice_on_the_machine_is_delivered_once()
        {
            var punches = new[] { Punches.At("4", "2026-11-23 09:02:15"), Punches.At("4", "2026-11-23 09:02:15", 407) };

            Assert.AreEqual(1, PunchDelivery.Plan(punches, null, Target, Machine, null, FirstFrom, Now).Punches.Count);
        }

        [TestMethod]
        public void Recording_keeps_the_newest_punch_and_the_window_before_it_and_drops_damaged_entries()
        {
            var state = new DeliveryState { Target = Target, Machine = Machine, Recent = new List<string> { "garbage", "4|not a time", "1|2026-11-01T08:00:00" } };

            PunchDelivery.Record(state, new[] { Punches.At("4", "2026-11-24 09:02:15"), Punches.At("7", "2026-11-21 10:00:00"), Punches.At("9", "2026-11-21 09:00:00") });

            Assert.AreEqual(new DateTime(2026, 11, 24, 9, 2, 15), state.Through);
            CollectionAssert.AreEqual(new[] { "7|2026-11-21T10:00:00", "4|2026-11-24T09:02:15" }, state.Recent, "oldest first; 21 Nov 09:00 is outside the window");
        }

        // ------------------------------------------------------------------ whole runs

        [TestMethod]
        public void Runs_into_a_csv_file_add_each_punch_once()
        {
            using (var folder = new TempFolder())
            {
                string csv = folder.File("punches.csv");
                var reading = Reading(Punches.At("4", "2026-11-23 09:02:15"), Punches.At("7", "2026-11-23 10:02:00"));

                using (var output = new CsvOutput(csv))
                {
                    DeliveryReport first = Run(output, reading, folder.Path);
                    Assert.AreEqual(2, first.Delivered);
                    Assert.IsTrue(first.Restarted);

                    Assert.AreEqual(0, Run(output, reading, folder.Path).Delivered, "nothing new");

                    reading.Punches.Add(Punches.At("4", "2026-11-23 19:01:30", 407));
                    Assert.AreEqual(1, Run(output, reading, folder.Path).Delivered);
                }

                CollectionAssert.AreEqual(new[]
                {
                    CsvOutput.Header,
                    "RSS2025TEST0001,4,2026-11-23,09:02:15,1",
                    "RSS2025TEST0001,7,2026-11-23,10:02:00,1",
                    "RSS2025TEST0001,4,2026-11-23,19:01:30,407"
                }, File.ReadAllLines(csv));
                Assert.IsTrue(File.Exists(folder.File(AgentState.FileName)));
            }
        }

        [TestMethod]
        public void After_a_failed_batch_the_next_run_delivers_only_what_did_not_arrive()
        {
            using (var folder = new TempFolder())
            {
                var reading = Reading(
                    Punches.At("1", "2026-11-23 09:00:00"), Punches.At("2", "2026-11-23 09:01:00"),
                    Punches.At("3", "2026-11-23 09:02:00"), Punches.At("4", "2026-11-23 09:03:00"), Punches.At("5", "2026-11-23 09:04:00"));

                var failing = new FakeOutput { BatchSize = 2, FailOnCall = 2 };
                var ex = Assert.ThrowsExactly<AgentException>(() => Run(failing, reading, folder.Path));
                StringAssert.Contains(ex.Message, "receiver down");

                var working = new FakeOutput { BatchSize = 2 };
                Assert.AreEqual(3, Run(working, reading, folder.Path).Delivered);
                CollectionAssert.AreEqual(new[] { "3", "4", "5" }, working.Calls.SelectMany(c => c).Select(p => p.MachineUserId).ToList());
                CollectionAssert.AreEqual(new[] { 2, 1 }, working.Calls.Select(c => c.Count).ToList(), "in batches");
            }
        }

        // ------------------------------------------------------------------ helpers

        private static DeliveryState Deliver(IEnumerable<PunchDto> punches, DeliveryState state)
        {
            DeliveryPlan plan = PunchDelivery.Plan(punches, state, Target, Machine, null, FirstFrom, Now);
            PunchDelivery.Record(plan.State, plan.Punches);
            return plan.State;
        }

        private static DeliveryReport Run(IPunchOutput output, MachineReading reading, string folder)
        {
            return PunchDelivery.RunAsync(output, reading, folder, null, FirstFrom, Now).GetAwaiter().GetResult();
        }

        private static MachineReading Reading(params PunchDto[] punches)
        {
            var reading = new MachineReading { Serial = Machine };
            reading.Punches.AddRange(punches);
            return reading;
        }

        private static List<string> Keys(IEnumerable<PunchDto> punches)
        {
            return punches.Select(PunchDelivery.Key).ToList();
        }

        private sealed class FakeOutput : IPunchOutput
        {
            public string Name
            {
                get { return "the receiver"; }
            }

            public string Target
            {
                get { return "fake:receiver"; }
            }

            public int BatchSize { get; set; } = 1000;

            /// <summary>The call (1, 2, ...) that fails; 0 for none.</summary>
            public int FailOnCall { get; set; }

            public List<List<PunchDto>> Calls { get; } = new List<List<PunchDto>>();

            public Task DeliverAsync(string machineSerial, IReadOnlyList<PunchDto> punches)
            {
                if (Calls.Count + 1 == FailOnCall) throw new AgentException("receiver down");
                Calls.Add(punches.ToList());
                return Task.CompletedTask;
            }

            public Task<string> CheckAsync(string machineSerial)
            {
                return Task.FromResult("ok");
            }

            public void Dispose()
            {
            }
        }
    }
}
