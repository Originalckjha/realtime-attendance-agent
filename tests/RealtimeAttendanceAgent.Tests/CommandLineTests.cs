using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RealtimeAttendanceAgent.Tests
{
    /// <summary>The agent's command line.</summary>
    [TestClass]
    public class CommandLineTests
    {
        [TestMethod]
        public void The_command_is_the_first_argument_that_is_not_an_option()
        {
            Assert.AreEqual("test", Program.FirstCommand(new[] { "--settings", "D:\\agent\\settings.json", "test" }));
            Assert.AreEqual("sync", Program.FirstCommand(new[] { "sync", "--from", "2026-11-01" }));
            Assert.IsNull(Program.FirstCommand(new[] { "--settings", "settings.json" }), "no command: sync");
            Assert.IsNull(Program.FirstCommand(Array.Empty<string>()));
        }

        [TestMethod]
        public void Options_are_found_in_any_case_and_need_a_value()
        {
            Assert.AreEqual("a.json", Program.Option(new[] { "sync", "--SETTINGS", "a.json" }, "--settings"));
            Assert.IsNull(Program.Option(new[] { "sync", "--settings" }, "--settings"));
            Assert.IsNull(Program.Option(new[] { "sync" }, "--from"));
        }

        [TestMethod]
        public void From_takes_a_date_as_year_month_day()
        {
            Assert.AreEqual(new DateTime(2026, 11, 1), Program.ParseDate("2026-11-01"));
            Assert.IsNull(Program.ParseDate(null));
            StringAssert.Contains(Assert.ThrowsExactly<SettingsException>(() => Program.ParseDate("01/11/2026")).Message, "yyyy-MM-dd");
        }
    }
}
