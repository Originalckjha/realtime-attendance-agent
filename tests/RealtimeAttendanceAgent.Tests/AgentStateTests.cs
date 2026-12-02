using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RealtimeAttendanceAgent.Tests
{
    /// <summary>What the agent remembers between runs (agent-state.json).</summary>
    [TestClass]
    public class AgentStateTests
    {
        private static readonly DateTime Now = new DateTime(2026, 11, 24, 10, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public void After_a_search_that_found_nothing_the_agent_waits_half_an_hour()
        {
            var state = new AgentState();
            Assert.IsTrue(state.MaySearch(Now));

            state.LastSearchFailedUtc = Now;
            Assert.IsFalse(state.MaySearch(Now.AddMinutes(29)));
            Assert.IsTrue(state.MaySearch(Now.AddMinutes(30)));
            Assert.IsTrue(state.MaySearch(Now.AddMinutes(-5)), "a clock set back does not stop the search for ever");
        }

        [TestMethod]
        public void With_an_older_HRHub_the_agent_sends_the_punches_itself_every_12_hours()
        {
            var state = new AgentState();
            Assert.IsTrue(state.NeedsOwnSync(Now), "never sent");

            state.LastSyncUtc = Now;
            Assert.IsFalse(state.NeedsOwnSync(Now.AddHours(11.9)));
            Assert.IsTrue(state.NeedsOwnSync(Now.AddHours(12)));
        }

        [TestMethod]
        public void Scheduled_runs_repeat_the_clock_warning_at_most_once_an_hour()
        {
            var state = new AgentState();
            Assert.IsTrue(state.MayWarnAboutClock(Now));

            state.LastClockWarningUtc = Now;
            Assert.IsFalse(state.MayWarnAboutClock(Now.AddMinutes(59)));
            Assert.IsTrue(state.MayWarnAboutClock(Now.AddHours(1)));
        }

        [TestMethod]
        public void The_state_survives_a_restart_and_a_damaged_file_is_ignored()
        {
            using (var folder = new TempFolder())
            {
                var saved = new AgentState
                {
                    LastSyncUtc = Now,
                    LastSearchFailedUtc = Now.AddMinutes(-3),
                    Delivery = new DeliveryState
                    {
                        Target = "csv:C:\\ATTENDANCE\\PUNCHES.CSV",
                        Machine = "RSS2025TEST0001",
                        Through = new DateTime(2026, 11, 24, 9, 2, 15),
                        Recent = new List<string> { "4|2026-11-24T09:02:15" }
                    }
                };
                Assert.IsTrue(saved.Save(folder.Path));

                AgentState loaded = AgentState.Load(folder.Path);
                Assert.AreEqual(Now, loaded.LastSyncUtc.Value.ToUniversalTime());
                Assert.AreEqual(Now.AddMinutes(-3), loaded.LastSearchFailedUtc.Value.ToUniversalTime());
                Assert.AreEqual("csv:C:\\ATTENDANCE\\PUNCHES.CSV", loaded.Delivery.Target);
                Assert.AreEqual(new DateTime(2026, 11, 24, 9, 2, 15), loaded.Delivery.Through);
                CollectionAssert.AreEqual(new[] { "4|2026-11-24T09:02:15" }, loaded.Delivery.Recent);

                File.WriteAllText(Path.Combine(folder.Path, AgentState.FileName), "]]] not json");
                AgentState damaged = AgentState.Load(folder.Path);
                Assert.IsNull(damaged.LastSyncUtc);
                Assert.IsNull(damaged.Delivery);
                Assert.IsNull(AgentState.Load(Path.Combine(folder.Path, "missing")).LastSyncUtc);
                Assert.IsFalse(new AgentState().Save(Path.Combine(folder.Path, "missing")), "a folder that is not there: the agent carries on");
            }
        }
    }
}
