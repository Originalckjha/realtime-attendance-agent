using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RealtimeAttendanceAgent.Tests
{
    /// <summary>The csv output: one line per punch, only ever added to, and clear about a file another program holds.</summary>
    [TestClass]
    public class CsvOutputTests
    {
        private const string Machine = "RSS2025TEST0001";

        [TestMethod]
        public void The_first_delivery_writes_the_header_then_one_line_per_punch()
        {
            using (var folder = new TempFolder())
            {
                string path = folder.File("punches.csv");
                using (var output = new CsvOutput(path))
                {
                    output.DeliverAsync(Machine, new[] { Punches.At("4", "2026-11-18 09:02:15"), Punches.At("12", "2026-11-18 18:31:40", 407) }).GetAwaiter().GetResult();
                }

                Assert.AreEqual(
                    "Machine,User,Date,Time,VerifyMode\r\n" +
                    "RSS2025TEST0001,4,2026-11-18,09:02:15,1\r\n" +
                    "RSS2025TEST0001,12,2026-11-18,18:31:40,407\r\n",
                    File.ReadAllText(path));
                byte[] bytes = File.ReadAllBytes(path);
                Assert.AreEqual((byte)'M', bytes[0], "UTF-8 without a byte order mark");
            }
        }

        [TestMethod]
        public void Later_deliveries_add_lines_without_a_second_header()
        {
            using (var folder = new TempFolder())
            {
                string path = folder.File("punches.csv");
                using (var output = new CsvOutput(path))
                {
                    output.DeliverAsync(Machine, new[] { Punches.At("4", "2026-11-18 09:02:15") }).GetAwaiter().GetResult();
                    output.DeliverAsync(Machine, new[] { Punches.At("7", "2026-11-19 10:00:00") }).GetAwaiter().GetResult();
                    output.DeliverAsync(Machine, Array.Empty<PunchDto>()).GetAwaiter().GetResult();
                }

                CollectionAssert.AreEqual(new[]
                {
                    CsvOutput.Header, "RSS2025TEST0001,4,2026-11-18,09:02:15,1", "RSS2025TEST0001,7,2026-11-19,10:00:00,1"
                }, File.ReadAllLines(path));
            }
        }

        [TestMethod]
        public void A_last_line_without_its_line_break_is_ended_before_new_lines()
        {
            using (var folder = new TempFolder())
            {
                string path = folder.File("punches.csv");
                File.WriteAllText(path, CsvOutput.Header + "\r\nRSS2025TEST0001,4,2026-11-18,09:02:15,1");

                using (var output = new CsvOutput(path))
                {
                    output.DeliverAsync(Machine, new[] { Punches.At("7", "2026-11-19 10:00:00") }).GetAwaiter().GetResult();
                }

                CollectionAssert.AreEqual(new[]
                {
                    CsvOutput.Header, "RSS2025TEST0001,4,2026-11-18,09:02:15,1", "RSS2025TEST0001,7,2026-11-19,10:00:00,1"
                }, File.ReadAllLines(path));
            }
        }

        [TestMethod]
        public void The_files_folder_is_created()
        {
            using (var folder = new TempFolder())
            {
                string path = Path.Combine(folder.Path, "Attendance", "2026", "punches.csv");
                using (var output = new CsvOutput(path))
                {
                    output.DeliverAsync(Machine, new[] { Punches.At("4", "2026-11-18 09:02:15") }).GetAwaiter().GetResult();
                }
                Assert.AreEqual(2, File.ReadAllLines(path).Length);
            }
        }

        [TestMethod]
        public void Values_with_commas_quotes_or_line_breaks_are_quoted()
        {
            Assert.AreEqual("RSS2025TEST0001", CsvOutput.Field("RSS2025TEST0001"));
            Assert.AreEqual("\"a,b\"", CsvOutput.Field("a,b"));
            Assert.AreEqual("\"say \"\"hi\"\"\"", CsvOutput.Field("say \"hi\""));
            Assert.AreEqual("\"two\nlines\"", CsvOutput.Field("two\nlines"));
            Assert.AreEqual(string.Empty, CsvOutput.Field(null));
            Assert.AreEqual("\"MACHINE,1\",4,2026-11-18,09:02:15,1", CsvOutput.Line("MACHINE,1", Punches.At("4", "2026-11-18 09:02:15")));
        }

        [TestMethod]
        public void A_file_another_program_holds_open_fails_with_a_clear_message_and_works_once_closed()
        {
            using (var folder = new TempFolder())
            {
                string path = folder.File("punches.csv");
                File.WriteAllText(path, CsvOutput.Header + "\r\n");
                using (var output = new CsvOutput(path))
                {
                    using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))   // like Excel
                    {
                        var ex = Assert.ThrowsExactly<AgentException>(() => output.DeliverAsync(Machine, new[] { Punches.At("4", "2026-11-18 09:02:15") }).GetAwaiter().GetResult());
                        StringAssert.Contains(ex.Message, path);
                        StringAssert.Contains(ex.Message, "close it");
                        Assert.ThrowsExactly<AgentException>(() => output.CheckAsync(Machine).GetAwaiter().GetResult());
                    }

                    output.DeliverAsync(Machine, new[] { Punches.At("4", "2026-11-18 09:02:15") }).GetAwaiter().GetResult();
                }
                Assert.AreEqual(2, File.ReadAllLines(path).Length);
            }
        }

        [TestMethod]
        public void The_check_changes_nothing()
        {
            using (var folder = new TempFolder())
            {
                string path = folder.File("punches.csv");
                using (var output = new CsvOutput(path))
                {
                    StringAssert.Contains(output.CheckAsync(Machine).GetAwaiter().GetResult(), "a new file");
                    Assert.IsFalse(File.Exists(path), "no empty file is left behind");
                    Assert.AreEqual(0, Directory.GetFiles(folder.Path).Length, "nor the write test");

                    File.WriteAllText(path, CsvOutput.Header + "\r\n");
                    StringAssert.Contains(output.CheckAsync(Machine).GetAwaiter().GetResult(), path);
                    Assert.AreEqual(CsvOutput.Header + "\r\n", File.ReadAllText(path));
                }
            }
        }

        [TestMethod]
        public void The_same_file_in_any_spelling_keeps_its_delivery_state()
        {
            Assert.AreEqual(new CsvOutput(@"D:\Attendance\punches.csv").Target, new CsvOutput(@"d:\attendance\PUNCHES.CSV").Target);
            Assert.AreNotEqual(new CsvOutput(@"D:\Attendance\punches.csv").Target, new CsvOutput(@"D:\Attendance\other.csv").Target);
            Assert.AreEqual(@"D:\Attendance\punches.csv", new CsvOutput(@"D:\Attendance\punches.csv").Name);
        }
    }
}
