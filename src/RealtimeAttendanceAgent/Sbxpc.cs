using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace RealtimeAttendanceAgent
{
    /// <summary>
    /// The part of Realtime's 64-bit SBXPC library (SBXPCDLL64.dll, header SBXPCDLL_API.h) the agent uses. Realtime's
    /// own software uses this library for the RS9N, RS9W, RS850, T302, T304 and the other "SB2960" models.
    /// <para>
    /// Read-only on purpose: only connecting, the serial number and reading punches are declared. Nothing that changes
    /// the machine (set, delete, empty, enable/disable, clear, power) is declared, so the agent cannot do it. Unlike
    /// Realtime's software, the agent does not lock the keypad while reading and does not mark punches as read.
    /// </para>
    /// </summary>
    internal static class Sbxpc
    {
        private const string Dll = "SBXPCDLL64.dll";

        [DllImport(Dll, EntryPoint = "_DotNET")]
        private static extern void DotNET();

        [DllImport(Dll, EntryPoint = "_ConnectTcpip")]
        private static extern int ConnectTcpip(int machineNumber, ref IntPtr ipAddressBstr, int port, int password);

        [DllImport(Dll, EntryPoint = "_Disconnect")]
        private static extern void Disconnect(int machineNumber);

        [DllImport(Dll, EntryPoint = "_GetLastError")]
        private static extern int GetLastError(int machineNumber, out int errorCode);

        [DllImport(Dll, EntryPoint = "_GetSerialNumber")]
        private static extern int GetSerialNumber(int machineNumber, ref IntPtr serialBstr);

        [DllImport(Dll, EntryPoint = "_ReadAllGLogData")]
        private static extern int ReadAllGLogData(int machineNumber);

        [DllImport(Dll, EntryPoint = "_GetAllGLogData")]
        private static extern int GetAllGLogData(int machineNumber, out int tMachineNumber, out int enrollNumber, out int eMachineNumber,
            out int verifyMode, out int year, out int month, out int day, out int hour, out int minute, out int second);

        private static bool _initialised;

        /// <summary>Reads the machine's serial number and every punch it holds, then disconnects.</summary>
        public static MachineReading Read(string ipAddress, int port, int machineNumber, int password)
        {
            if (!Connect(ipAddress, port, machineNumber, password))
            {
                throw new MachineConnectException(string.Format(CultureInfo.InvariantCulture,
                    "Cannot connect to the attendance machine at {0}:{1} ({2}). Check that it is switched on, its IP address and port " +
                    "(machine Menu > Comm), and that this PC is on the same network.", ipAddress, port, LastError(machineNumber)));
            }

            try
            {
                var reading = new MachineReading { Serial = Serial(machineNumber) };
                if (ReadAllGLogData(machineNumber) == 0)
                {
                    int code;
                    GetLastError(machineNumber, out code);
                    if (code == 0 || code == 6) return reading; // no punches stored (6 = ERR_LOG_END)
                    throw new AgentException("The attendance machine refused to send its punches (" + ErrorName(code) + ").");
                }

                int tMachine, enroll, eMachine, verify, y, mo, d, h, mi, s;
                while (GetAllGLogData(machineNumber, out tMachine, out enroll, out eMachine, out verify, out y, out mo, out d, out h, out mi, out s) != 0)
                {
                    DateTime time;
                    try
                    {
                        time = new DateTime(y, mo, d, h, mi, s, DateTimeKind.Unspecified);
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        reading.InvalidDates++;
                        continue;
                    }
                    reading.Punches.Add(new PunchDto { MachineUserId = enroll.ToString(CultureInfo.InvariantCulture), Time = time, VerifyMode = verify });
                }
                return reading;
            }
            finally
            {
                Disconnect(machineNumber);
            }
        }

        /// <summary>
        /// Connects, reads the serial number and disconnects: how the agent recognises the machine when it looks for it on
        /// the network. False when the device at that address does not accept the machine's connection.
        /// </summary>
        public static bool TryReadSerial(string ipAddress, int port, int machineNumber, int password, out string serial)
        {
            serial = null;
            if (!Connect(ipAddress, port, machineNumber, password)) return false;
            try
            {
                serial = Serial(machineNumber);
                return true;
            }
            finally
            {
                Disconnect(machineNumber);
            }
        }

        private static bool Connect(string ipAddress, int port, int machineNumber, int password)
        {
            Initialise();
            IntPtr ip = Marshal.StringToBSTR(ipAddress);
            try
            {
                return ConnectTcpip(machineNumber, ref ip, port, password) != 0;
            }
            finally
            {
                Marshal.FreeBSTR(ip);
            }
        }

        /// <summary>The library's first call (Realtime's own .NET software makes it once at start-up), with a clear message when the library is missing or wrong.</summary>
        private static void Initialise()
        {
            if (_initialised) return;
            try
            {
                DotNET();
            }
            catch (DllNotFoundException ex)
            {
                throw new AgentException("Realtime's SBXPC library is missing next to the agent (SBXPCDLL64.dll, SBPCCOMM64.dll and GEN_FONT64.dll, " +
                                         "from the Dll folder of Realtime's Data Transfer Utility; see README.md): " + ex.Message);
            }
            catch (BadImageFormatException ex)
            {
                throw new AgentException(Dll + " next to the agent is not the 64-bit library from Realtime's Data Transfer Utility: " + ex.Message);
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new AgentException(Dll + " next to the agent is not Realtime's SBXPC library: " + ex.Message);
            }
            _initialised = true;
        }

        private static string Serial(int machineNumber)
        {
            IntPtr serial = IntPtr.Zero;
            if (GetSerialNumber(machineNumber, ref serial) == 0 || serial == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringBSTR(serial);
            }
            finally
            {
                Marshal.FreeBSTR(serial);
            }
        }

        private static string LastError(int machineNumber)
        {
            int code;
            GetLastError(machineNumber, out code);
            return ErrorName(code);
        }

        /// <summary>Error codes of _GetLastError, named as in Realtime's own software.</summary>
        private static string ErrorName(int code)
        {
            switch (code)
            {
                case 0: return "no error reported";
                case 1: return "ERR_COMPORT_ERROR";
                case 2: return "ERR_WRITE_FAIL";
                case 3: return "ERR_READ_FAIL";
                case 4: return "ERR_INVALID_PARAM";
                case 5: return "ERR_NON_CARRYOUT: the machine did not answer or refused (wrong port, machine number or comm password?)";
                case 6: return "ERR_LOG_END";
                case 7: return "ERR_MEMORY";
                case 8: return "ERR_MULTIUSER: another program is connected to the machine";
                default: return "error " + code.ToString(CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>What was read from the machine.</summary>
    internal sealed class MachineReading
    {
        public string Serial { get; set; }
        public List<PunchDto> Punches { get; } = new List<PunchDto>();

        /// <summary>Punches with an impossible date (skipped).</summary>
        public int InvalidDates { get; set; }

        /// <summary>Set when the machine was found at a new address (HRHub shows it after "Refresh from machine").</summary>
        public string Note { get; set; }

        /// <summary>How long reading took.</summary>
        public long ElapsedMilliseconds { get; set; }
    }

    /// <summary>One punch: the machine user's number, the time on the machine's clock (no time zone) and the verify mode.</summary>
    internal sealed class PunchDto
    {
        public string MachineUserId { get; set; }
        public DateTime Time { get; set; }
        public int VerifyMode { get; set; }
    }

    /// <summary>A failure with a message for the person reading the log.</summary>
    internal class AgentException : Exception
    {
        public AgentException(string message) : base(message)
        {
        }
    }

    /// <summary>Nothing at the address accepted the machine's connection.</summary>
    internal sealed class MachineConnectException : AgentException
    {
        public MachineConnectException(string message) : base(message)
        {
        }
    }
}
