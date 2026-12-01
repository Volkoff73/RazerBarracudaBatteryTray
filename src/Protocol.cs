using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace BarracudaBatteryTray
{
    public class BatteryReading
    {
        public int Millivolts;
        public int Percent;
        public bool Charging;
        public int SpreadMv;
    }

    public static class BarracudaProtocol
    {
        public const ushort RazerVid = 0x1532;
        public static readonly ushort[] DonglePids = { 0x0550, 0x0552 };
        const ushort VendorUsagePage = 0xFF00;
        const int DefaultTimeoutMs = 800;
        const byte RaceGetBattery = 0x31;

        // 3 fast samples (~240 ms total in remote mode instead of 2.1 s) to get a stable median voltage
        // without blocking the dongle or catching long audio playback voltage sags as false charging.
        const int SampleCount = 3;
        const int SampleDelayMs = 120;

        // Above any resting Li-ion open-circuit voltage (100% rest is ~4150 mV), so >= 4185 mV means charger rail is active.
        public const int ChargeVoltageMv = 4185;

        // Calibrated Li-ion discharge curve for Razer Barracuda X (2022) (0%, 10%, ... 100%).
        // Indices: 0%=3300, 10%=3600, 20%=3700, 30%=3750, 40%=3800, 50%=3850, 60%=3910, 70%=3970, 80%=4050, 90%=4095, 100%=4140
        // Aligned with Razer Audio readings: 4017 mV -> 76%, 4140 mV -> 100%.
        static readonly int[] Curve = { 3300, 3600, 3700, 3750, 3800, 3850, 3910, 3970, 4050, 4095, 4140 };
        static byte sequence;
        static HidInfo cachedInterface;

        public static List<HidInfo> FindControlInterfaces()
        {
            return Hid.Enumerate(RazerVid, DonglePids)
                .Where(i => i.UsagePage == VendorUsagePage && i.OutputLength > 0 && i.InputLength > 0)
                .OrderBy(i => i.InputLength == 64 && i.OutputLength == 64 ? 0 : 1)
                .ToList();
        }

        public static BatteryReading Read(out string status)
        {
            HidInfo cached = cachedInterface;
            if (cached != null)
            {
                try
                {
                    using (var dev = new HidDevice(cached))
                    {
                        BatteryReading reading = Query(dev);
                        if (reading != null)
                        {
                            status = null;
                            return reading;
                        }
                        // Dongle answered locally (headset is off or out of range) — no need to re-enumerate
                        status = "Наушники выключены или вне зоны";
                        return null;
                    }
                }
                catch
                {
                    // Cached device path is no longer valid (dongle unplugged/replugged) — fall back to full scan
                    cachedInterface = null;
                }
            }

            List<HidInfo> candidates = FindControlInterfaces();
            if (candidates.Count == 0)
            {
                status = "Донгл не подключён";
                return null;
            }
            string error = null;
            bool answered = false;
            foreach (HidInfo info in candidates)
            {
                try
                {
                    using (var dev = new HidDevice(info))
                    {
                        BatteryReading reading = Query(dev);
                        if (reading != null)
                        {
                            cachedInterface = info;
                            status = null;
                            return reading;
                        }
                    }
                    answered = true;
                }
                catch (Exception e)
                {
                    error = e.Message;
                }
            }
            status = answered || error == null ? "Наушники выключены или вне зоны" : "Ошибка: " + error;
            return null;
        }

        static byte ReportId(HidInfo info)
        {
            if (info.OutputReportId != 0) return info.OutputReportId;
            return (byte)(info.ProductId == 0x0550 ? 0x02 : 0x01);
        }

        static BatteryReading Query(HidDevice dev)
        {
            dev.Flush();
            if (ReportId(dev.Info) != 0x02 && !EnterMacronixAppMode(dev)) return null;

            byte[] reply = Race(dev, 0x0E, 0x02, 0xE1, 0x01);
            if (reply == null || reply[12] != 0x00) return null;

            var samples = new List<int>(SampleCount);
            try
            {
                for (int i = 0; i < SampleCount; i++)
                {
                    if (i > 0) Thread.Sleep(SampleDelayMs);
                    reply = Race(dev, 0x06, 0x01, 0x00, RaceGetBattery);
                    if (reply == null || reply.Length < 15 || reply[12] != 0x00) continue;
                    int sample = reply[13] | (reply[14] << 8);
                    if (sample >= 2500 && sample <= 4500) samples.Add(sample);
                }
            }
            finally
            {
                Race(dev, 0x0E, 0x02, 0xE1, 0x00);
            }
            if (samples.Count == 0) return null;

            samples.Sort();
            int medianMv = samples[samples.Count / 2];
            int spreadMv = samples[samples.Count - 1] - samples[0];

            // Primary hardware charging indicator: charger boosts rail voltage >= 4185 mV (or >= 35 mV instantaneous charger ripple).
            // Additional trend-based charging detection is handled in Program.cs across consecutive polls.
            bool charging = medianMv >= ChargeVoltageMv || spreadMv >= 35;

            return new BatteryReading
            {
                Millivolts = medianMv,
                Percent = ToPercent(medianMv),
                Charging = charging,
                SpreadMv = spreadMv
            };
        }

        static byte[] Race(HidDevice dev, byte group, params byte[] body)
        {
            byte seq = NextSequence();
            var race = new byte[4 + body.Length];
            race[0] = 0x50;
            race[1] = 0x41;
            race[2] = group;
            race[3] = seq;
            Array.Copy(body, 0, race, 4, body.Length);
            Func<byte[], bool> matches = p => p.Length >= 13 && p[0] == 0x50 && p[1] == 0x49
                && p[10] == group && p[11] == (0x80 | seq);
            return ReportId(dev.Info) == 0x02 ? SendYsTech(dev, race, matches) : SendMacronix(dev, race, matches);
        }

        static byte NextSequence()
        {
            sequence = (byte)(sequence % 127 + 1);
            return sequence;
        }

        static byte[] SendYsTech(HidDevice dev, byte[] race, Func<byte[], bool> matches)
        {
            var frame = new byte[dev.Info.OutputLength];
            frame[0] = 0x02;
            frame[1] = 0x80;
            frame[2] = (byte)race.Length;
            Array.Copy(race, 0, frame, 5, race.Length);
            ushort crc = Crc16Xmodem(frame);
            frame[3] = (byte)crc;
            frame[4] = (byte)(crc >> 8);

            bool accepted = false;
            for (int attempt = 0; attempt < 5 && !accepted; attempt++)
            {
                if (attempt > 0) Thread.Sleep(50);
                if (!dev.Write(frame, DefaultTimeoutMs)) return null;
                byte[] status = dev.GetInputReport(0x02);
                if (status == null) return null;
                if (status[1] == (byte)'O') accepted = true;
                else if (status[1] != (byte)'F') return null;
            }
            if (!accepted) return null;

            return ReadUntil(dev, r =>
            {
                if (r.Length < 2 || r[0] != 0x02 || r[1] > r.Length - 2) return null;
                return FindFrame(r, 2, r[1], matches);
            });
        }

        static ushort Crc16Xmodem(byte[] data)
        {
            ushort crc = 0;
            foreach (byte b in data)
            {
                crc ^= (ushort)(b << 8);
                for (int i = 0; i < 8; i++)
                    crc = (ushort)((crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1);
            }
            return crc;
        }

        static bool EnterMacronixAppMode(HidDevice dev)
        {
            byte id = ReportId(dev.Info);
            if (!dev.Write(new byte[] { id, 0x40 }, DefaultTimeoutMs)) return false;
            byte[] mode = ReadUntil(dev, r => r.Length >= 4 && r[0] == id && r[1] == 0x40 ? r : null);
            return mode != null && mode[2] == 0x01 && mode[3] == 0x01;
        }

        static byte[] SendMacronix(HidDevice dev, byte[] race, Func<byte[], bool> matches)
        {
            byte id = ReportId(dev.Info);
            var frame = new byte[3 + race.Length];
            frame[0] = id;
            frame[1] = 0x80;
            frame[2] = (byte)race.Length;
            Array.Copy(race, 0, frame, 3, race.Length);
            if (!dev.Write(frame, DefaultTimeoutMs)) return null;

            return ReadUntil(dev, r =>
            {
                if (r.Length < 3 || r[0] != id || r[1] != 0x80 || r[2] > r.Length - 3) return null;
                return FindFrame(r, 3, r[2], matches);
            });
        }

        static byte[] FindFrame(byte[] report, int offset, int length, Func<byte[], bool> matches)
        {
            const int HeaderLength = 10;
            int end = Math.Min(offset + length, report.Length);
            for (int pos = offset; pos + HeaderLength <= end; )
            {
                if (report[pos] != 0x50 || report[pos + 1] != 0x49) return null;
                int payloadLength = report[pos + 8] | (report[pos + 9] << 8);
                int frameEnd = pos + HeaderLength + payloadLength;
                if (frameEnd > end) return null;
                var frame = new byte[HeaderLength + payloadLength];
                Array.Copy(report, pos, frame, 0, frame.Length);
                if (matches(frame)) return frame;
                pos = frameEnd;
            }
            return null;
        }

        static byte[] ReadUntil(HidDevice dev, Func<byte[], byte[]> extract)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(DefaultTimeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                byte[] r = dev.Read(Math.Max(remaining, 1));
                if (r == null) return null;
                byte[] result = extract(r);
                if (result != null) return result;
            }
            return null;
        }

        public static int ToPercent(int mv)
        {
            if (mv <= Curve[0]) return 0;
            for (int i = 1; i < Curve.Length; i++)
            {
                if (mv < Curve[i])
                {
                    double ratio = (double)(mv - Curve[i - 1]) / (Curve[i] - Curve[i - 1]);
                    return (i - 1) * 10 + (int)Math.Round(ratio * 10.0);
                }
            }
            return 100;
        }
    }
}
