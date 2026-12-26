// Do registers 0x22D and 0x22E of the IT8689E and IT8696E hold two more bits of each voltage?
//
//   volt-bits.exe [minutes]    default 30. Stops earlier when every voltage is settled. Ctrl+C or closing the window
//                              stops it too. Writes volt-bits-<date>.txt and .csv next to the program
//   volt-bits.exe FILE.csv     evaluates the file of an earlier run; doesn't touch the hardware
//   volt-bits.exe simulate     runs the test on a made-up chip; doesn't touch the hardware
//   volt-bits.exe self-test    checks the evaluation with made-up numbers; doesn't touch the hardware
//
// What it does on the chip: reads 0x20-0x28 in bank 0 and 0x2D/0x2E in bank 2, through LibreHardwareMonitor's own code
// and lock. While it samples, the only write is the bank selection (bits 5-6 of register 0x06): bank 2 for a moment,
// then back to bank 0. At the start, LibreHardwareMonitor looks for the chips as in FanControl (configuration mode, and
// the IT8883 bridge if it is in the way). No fan, voltage or limit is changed.
//
// How it decides: value = register * 4 + two bits. When the register goes up by one, the right two bits fall from 3
// (or 2) to 0 (or 1), so the value moves by 1 to 3. Any other two bits don't know of it: 1 has a chance of 1 in 16,
// 1 or 2 of 3 in 16, 1 to 3 of 6 in 16. "Shown" means that chance would do it less than once in 100,000 tests.
// The chip renews its voltages about once a second, so only samples that differ count as readings.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using LibreHardwareMonitor.Hardware;

int[] inputs = { 0x20, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x28 };      // the order of the pairs in 0x22D, 0x22E
const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
string[] names = inputs.Select(i => $"0x{i:X2}").ToArray();
string Pair(int p) => $"0x22{(p < 4 ? 'D' : 'E')} bits {p % 4 * 2}-{p % 4 * 2 + 1}";

if (args.Length > 0 && args[0] == "self-test")
    return SelfTest();

if (args.Length > 0 && File.Exists(args[0]))                            // evaluates the file of an earlier run
{
    Report(File.ReadLines(args[0]).Skip(1).Select(l => l.Split(',').Select(int.Parse).ToArray()).ToList(), Console.WriteLine);
    return 0;
}

bool simulate = args.Length > 0 && args[0] == "simulate";
double minutes = args.Length > 0 && double.TryParse(args[^1], System.Globalization.CultureInfo.InvariantCulture, out double given) ? Math.Clamp(given, 0.1, 240) : 30;
string result = Path.Combine(AppContext.BaseDirectory, $"volt-bits-{DateTime.Now:yyyyMMdd-HHmmss}");      // + .txt and .csv, written as the test goes on
bool stop = false, closing = false;
using var finished = new ManualResetEventSlim();
void Close(PosixSignalContext c)                                        // the window is closed or Windows shuts down: 5 seconds are left
{
    c.Cancel = true;
    (closing, stop) = (true, true);
    finished.Wait(4500);
}

using PosixSignalRegistration closed = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Close), shutdown = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Close);
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop = true; };
Computer computer = simulate ? null : new Computer { IsMotherboardEnabled = true };
int exit = 1;
try
{
    if (simulate)
    {
        exit = Simulate();
    }
    else
    {
        computer.Open();
        exit = Measure();
    }
}
catch (Exception e)
{
    Say($"Stopped: {(e is TargetInvocationException t ? t.InnerException : e)?.Message}");
}

computer?.Close();
finished.Set();
if (!closing && !Console.IsInputRedirected)
{
    Console.Write($"Please send the files {Path.GetFileName(result)}.txt and .csv. Press Enter to close. ");
    Console.ReadLine();
}

return exit;

// To the window and the text file
void Say(string line)
{
    Console.WriteLine(line);
    File.AppendAllText(result + ".txt", line + Environment.NewLine);
}

int Measure()
{
    string[] known = { "/lpc/it8689e", "/lpc/it8696e" };
    IHardware[] chips = computer.Hardware.SelectMany(h => h.SubHardware).ToArray();
    IHardware chip = chips.FirstOrDefault(h => known.Any(k => h.Identifier.ToString().StartsWith(k, StringComparison.Ordinal)));
    object superIO = chip?.GetType().GetField("_superIO", Inst)?.GetValue(chip);
    (MethodInfo readByte, MethodInfo selectBank, MethodInfo wait, MethodInfo release) = superIO == null ? default : Library(superIO.GetType());
    string board = computer.Hardware.FirstOrDefault()?.Name ?? "unknown board";
    if (readByte == null || selectBank == null || wait == null || release == null)
    {
        Say($"{board}, chips found: {(chips.Length > 0 ? string.Join(", ", chips.Select(c => c.Name)) : "none")}");
        Say(chip == null ? "No IT8689E or IT8696E found (administrator rights? PawnIO installed?). Nothing read." : "LibreHardwareMonitor's functions not found (another version?). Nothing read.");
        return 1;
    }

    int Read(int register)
    {
        object[] a = { (byte)register, false };
        object value = readByte.Invoke(superIO, a);
        return (bool)a[1] ? (byte)value : throw new IOException($"register 0x{register:X2} gave no answer");
    }

    superIO.GetType().GetField("_bankCount", Inst)?.SetValue(superIO, 4);       // older versions know the banks of the IT8689E only
    foreach (ISensor s in chip.Sensors.Where(s => s.SensorType == SensorType.Voltage))
        if (Array.IndexOf(inputs, 0x20 + s.Index) is >= 0 and int n)
            names[n] = s.Name;
    return Test($"{board}, {chip.Name}", Read, bank => selectBank.Invoke(superIO, new object[] { (byte)bank }),
                () => (bool)wait.Invoke(null, new object[] { 200 }), () => release.Invoke(null, null));
}

// A made-up chip that renews its voltages at every sample
int Simulate()
{
    var random = new Random(1);
    var registers = new int[0x100];
    int bank = 0, d = 0, e = 0;
    double time = 0;
    void Renew()
    {
        (time, d, e) = (time + 0.1, 0, 0);
        for (int i = 0; i < 8; i++)
        {
            int ten = (int)(300 + 40 * i + 6 * Math.Sin(time + i) + random.NextDouble() * 2);
            registers[inputs[i]] = ten >> 2;
            if (i < 4) d |= (ten & 3) << 2 * i; else e |= (ten & 3) << 2 * (i - 4);
        }
    }

    return Test("made-up board, made-up chip", r => r == 0x06 ? bank << 5 : bank == 0 ? registers[r] : r == 0x2D ? d : e, b => bank = b, () => { Renew(); return true; }, () => { });
}

int Test(string what, Func<int, int> read, Action<int> selectBank, Func<bool> take, Action release)
{
    Say($"{what}: reading for up to {minutes} min.");
    Console.WriteLine("Please use the PC meanwhile. The voltages have to move a little: play a game or run a memory test for a while,");
    Console.WriteLine("then leave the PC idle for a while. To stop earlier, press Ctrl+C or close the window: the result is kept.");
    Console.WriteLine();
    var samples = new List<int[]>();                                    // per sample: 8 voltages before, 0x22D, 0x22E, 8 voltages after
    var inBank2 = new System.Diagnostics.Stopwatch();
    int disturbed = 0, failed = 0, failedInARow = 0, busy = 0;
    DateTime end = DateTime.Now.AddMinutes(minutes), next = DateTime.Now.AddSeconds(5);
    using (var file = new StreamWriter(result + ".csv"))
    {
        file.WriteLine(string.Join(",", inputs.Select(i => $"{i:X2}").Concat(new[] { "22D", "22E" }).Concat(inputs.Select(i => $"{i:X2} again"))));
        while (DateTime.Now < end && !stop)
        {
            if (take())
            {
                try
                {
                    int[] sample = Sample(read, selectBank, inBank2);
                    failedInARow = 0;
                    if (sample != null)
                    {
                        samples.Add(sample);
                        file.WriteLine(string.Join(",", sample));
                    }
                    else
                    {
                        disturbed++;
                    }
                }
                catch (IOException) when (failedInARow < 20)
                {
                    failed++;
                    failedInARow++;
                }
                finally
                {
                    release();
                }
            }
            else
            {
                busy++;
            }

            if (DateTime.Now >= next)
            {
                file.Flush();
                List<int[]> readings = Readings(samples);
                string[] open = Open(readings).Select(i => names[i]).ToArray();
                string line = $"{Math.Max(0, (end - DateTime.Now).TotalMinutes):F0} min left, {readings.Count} readings, settled: {8 - open.Length} of 8{(open.Length is > 0 and < 8 ? $", open: {string.Join(", ", open)}" : "")}";
                Console.Write("\r" + (line.Length > 118 ? line[..118] : line).PadRight(118));
                next = DateTime.Now.AddSeconds(5);
                if (open.Length == 0)
                    break;
            }

            for (int i = 0; i < 5 && !stop; i++)
                Thread.Sleep(50);
        }
    }

    Console.WriteLine();
    int all = samples.Count + disturbed;
    Say($"Bank 2 was selected for about {(all > 0 ? inBank2.Elapsed.TotalMilliseconds / all : 0):F2} ms per sample. Left out: {disturbed} samples because the BIOS changed the bank, {failed} because a read failed, {busy} because another program held the lock.");
    Report(samples, Say);
    return 0;
}

// LibreHardwareMonitor's functions: read a register, select a bank, take and release the lock. Null: not as expected
(MethodInfo Read, MethodInfo Bank, MethodInfo Wait, MethodInfo Release) Library(Type chip)
{
    MethodInfo Get(Type type, string name, BindingFlags flags, Type returns, params Type[] takes)
    {
        MethodInfo m = type?.GetMethod(name, flags, takes);
        return m?.ReturnType == returns ? m : null;
    }

    Type mutexes = typeof(Computer).Assembly.GetType("LibreHardwareMonitor.Hardware.Mutexes");
    const BindingFlags shared = BindingFlags.Static | BindingFlags.Public;
    return (Get(chip, "ReadByte", Inst, typeof(byte), typeof(byte), typeof(bool).MakeByRefType()), Get(chip, "SelectBank", Inst, typeof(void), typeof(byte)) ?? Get(chip, "SelectBank", Inst, typeof(bool), typeof(byte)),
            Get(mutexes, "WaitIsaBus", shared, typeof(bool), typeof(int)), Get(mutexes, "ReleaseIsaBus", shared, typeof(void)));
}

// The eight voltages, 0x22D, 0x22E and the voltages again; null if the bank changed meanwhile. Bank 0 is selected afterwards, whatever happens
int[] Sample(Func<int, int> read, Action<int> selectBank, System.Diagnostics.Stopwatch inBank2)
{
    try
    {
        selectBank(0);
        int[] before = inputs.Select(read).ToArray();
        inBank2.Start();
        selectBank(2);
        int d = read(0x2D), e = read(0x2E), bank = read(0x06) >> 5 & 3;
        selectBank(0);
        inBank2.Stop();
        int[] after = inputs.Select(read).ToArray();
        return bank == 2 && (read(0x06) >> 5 & 3) == 0 ? before.Append(d).Append(e).Concat(after).ToArray() : null;
    }
    finally
    {
        inBank2.Stop();
        selectBank(0);
    }
}

// Samples that differ from the one before, without those in which a voltage changed: one per renewal by the chip
List<int[]> Readings(List<int[]> data)
{
    var readings = new List<int[]>();
    foreach (int[] s in data.Where(s => s.Take(8).SequenceEqual(s.Skip(10))))
        if (readings.Count == 0 || !readings[^1].SequenceEqual(s))
            readings.Add(s);
    return readings;
}

int Value(int[] sample, int input, int pair) => sample[input] * 4 + (sample[8 + pair / 4] >> pair % 4 * 2 & 3);

// How often the value moves by 1, 2, 3 ... 7 when the register goes up or down by one
int[] Moves(List<int[]> readings, int input, int pair)
{
    var moves = new int[8];
    for (int n = 1; n < readings.Count; n++)
    {
        int up = readings[n][input] - readings[n - 1][input];
        if (up is 1 or -1)
            moves[up * (Value(readings[n], input, pair) - Value(readings[n - 1], input, pair))]++;
    }

    return moves;
}

// The chance that bits of something else would do as well as this pair does
double Chance(int[] moves)
{
    int steps = moves.Sum();
    double best = 1;
    for (int limit = 1; limit <= 3; limit++)
    {
        double p = limit * (limit + 1) / 32.0, sum = 0, term = Math.Pow(1 - p, steps);        // 1, 3 and 6 of the 16 combinations
        int close = moves.Take(limit + 1).Sum();
        for (int k = 0; k < close; k++)
        {
            sum += term;
            term *= (double)(steps - k) / (k + 1) * p / (1 - p);
        }

        best = Math.Min(best, 3 * (steps == 0 ? 1 : TailFrom(close, steps, p, sum)));
    }

    return Math.Min(1, best);
}

// 1 - sum loses its digits when it is tiny, so add up the tail itself then
double TailFrom(int close, int steps, double p, double below)
{
    if (1 - below > 1e-6)
        return 1 - below;
    double log = close * Math.Log(p) + (steps - close) * Math.Log(1 - p);
    for (int k = 1; k <= close; k++)
        log += Math.Log((double)(steps - close + k) / k);
    double term = Math.Exp(log), tail = 0;
    for (int k = close; k <= steps && term > 0; k++)
    {
        tail += term;
        term *= (double)(steps - k) / (k + 1) * p / (1 - p);
    }

    return tail;
}

(bool Shown, string Text) Judge(List<int[]> readings, int input)
{
    // Steady: at most one step in ten moves the value by more than 3. Needed too, because voltages can move together under
    // load, and then another voltage's bits look a little better than chance
    bool Fits(int[] m) => m.Sum() > 0 && Chance(m) < 1e-5 && m[1] + m[2] + m[3] >= 0.9 * m.Sum();
    int[] moves = Moves(readings, input, input);
    if (Fits(moves))
        return (true, "shown");
    int other = Enumerable.Range(0, 8).Where(p => p != input).Append(-1).First(p => p < 0 || Fits(Moves(readings, input, p)));
    int steps = moves.Sum();
    return (false, other >= 0 ? $"DOESN'T FIT, {Pair(other)} does" : steps == 0 ? "never moved by a step" : moves[1] + moves[2] + moves[3] >= 0.9 * steps ? "fits, but too few steps" : steps < 20 ? "too few steps" : "too unsteady to tell");
}

// The voltages that aren't settled. When two are left, one that never leaves its register value and one that moves a lot,
// their pairs can't be swapped if the still one's bits never take one of the four values: those of a moving voltage take all
int[] Open(List<int[]> readings)
{
    int[] open = Enumerable.Range(0, 8).Where(i => !Judge(readings, i).Shown).ToArray();
    if (open.Length == 1)
        return Judge(readings, open[0]).Text.StartsWith("DOESN'T", StringComparison.Ordinal) ? open : Array.Empty<int>();
    if (open.Length != 2 || readings.Count < 300)
        return open;
    int Values(int i) => readings.Select(s => s[i]).Distinct().Count();
    int[] Bits(int i) => Enumerable.Range(0, 4).Select(b => readings.Count(s => (Value(s, i, i) & 3) == b)).ToArray();
    (int still, int moving) = Values(open[0]) < Values(open[1]) ? (open[0], open[1]) : (open[1], open[0]);
    return Values(still) == 1 && Values(moving) >= 6 && Bits(still).Min() == 0 && Bits(moving).Min() > readings.Count / 10 ? Array.Empty<int>() : open;
}

int Report(List<int[]> data, Action<string> line)
{
    List<int[]> readings = Readings(data);
    line($"{data.Count} samples, {readings.Count} readings. Steps: how often the register moved by one. Close: how often the value then moved by 1, 2 or 3 only.");
    int fits = 0;
    for (int i = 0; i < 8; i++)
    {
        int[] moves = Moves(readings, i, i);
        (bool shown, string text) = Judge(readings, i);
        fits += shown ? 1 : 0;
        int[] values = readings.Select(s => Value(s, i, i)).DefaultIfEmpty().ToArray();
        line($"  0x{inputs[i]:X2} {names[i],-24} {Pair(i)}  value {values.Min(),4}-{values.Max(),-4} {moves.Sum(),4} steps, {moves[1],3} by 1, {moves[1] + moves[2] + moves[3],3} close: {text}");
    }

    if (fits < 8 && Open(readings).Length == 0)
        line(fits == 7 ? "  Seven pairs are shown, so the eighth can only belong to the voltage that is left. All settled."
                       : "  Six pairs are shown. The two left can't be swapped: one voltage never left its register value and its bits never take one of the four values, the other moves all the time and its bits take all four. All settled.");
    return fits;
}

int SelfTest()
{
    var random = new Random(1);
    List<int[]> Make(bool real)
    {
        var level = inputs.Select((_, i) => 300.0 + 40 * i + (i == 7 ? 0.5 : 0)).ToArray();
        var data = new List<int[]>();
        for (int n = 0; n < 1500; n++)
        {
            int[] ten = level.Select((v, i) => i == 7 ? (int)v : (int)(v + 6 * Math.Sin(n / 40.0 + i) + random.NextDouble() * 2)).ToArray();     // the last voltage never moves
            int d = 0, e = 0;
            for (int i = 0; i < 8; i++)
            {
                int bits = real ? ten[i] & 3 : random.Next(4);
                if (i < 4) d |= bits << 2 * i; else e |= bits << 2 * (i - 4);
            }

            int[] eight = ten.Select(v => v >> 2).ToArray();
            data.Add(eight.Append(d).Append(e).Concat(eight).ToArray());
        }

        return data;
    }

    // the library's functions exist, and the lock can be taken
    Assembly library = typeof(Computer).Assembly;
    var f = Library(library.GetType("LibreHardwareMonitor.Hardware.Motherboard.Lpc.IT87XX"));
    bool found = f.Read != null && f.Bank != null && f.Wait != null && f.Release != null
                 && library.GetType("LibreHardwareMonitor.Hardware.Motherboard.SuperIOHardware")?.GetField("_superIO", Inst) != null;
    library.GetType("LibreHardwareMonitor.Hardware.Mutexes")?.GetMethod("Open")?.Invoke(null, null);
    bool locked = found && (bool)f.Wait.Invoke(null, new object[] { 1000 });
    if (locked)
        f.Release.Invoke(null, null);

    // reading from a made-up chip: the bank decides what 0x2D and 0x2E are; once the bank jumps back, once a read fails
    int control = 0x18, jump = -1, fail = -1, reads = 0;
    int Fake(int register)
    {
        reads++;
        if (reads == fail)
            throw new IOException("made-up failure");
        if (reads == jump)
            control &= 0x9F;
        return register == 0x06 ? control : register + ((control >> 5 & 3) == 2 ? 0x80 : 0);
    }

    void FakeBank(int bank) => control = control & 0x9F | bank << 5;
    var watch = new System.Diagnostics.Stopwatch();
    int[] sample = Sample(Fake, FakeBank, watch);
    bool reading = sample?.Length == 18 && sample[0] == 0x20 && sample[8] == 0xAD && sample[9] == 0xAE && sample[17] == 0x28 && control == 0x18;
    (jump, reads) = (10, 0);
    reading &= Sample(Fake, FakeBank, watch) == null && control == 0x18;
    (jump, fail, reads) = (-1, 10, 0);
    try { Sample(Fake, FakeBank, watch); reading = false; } catch (IOException) { reading &= control == 0x18; }

    int right = Report(Make(true), Console.WriteLine), wrong = Report(Make(false), Console.WriteLine);
    Console.WriteLine($"library functions: {(found ? "found" : "NOT FOUND")}, lock: {(locked ? "works" : "DOESN'T WORK")}, reading from a made-up chip: {(reading ? "works" : "DOESN'T WORK")}");
    bool ok = right == 7 && wrong == 0 && found && locked && reading;
    Console.WriteLine(ok ? "self-test OK" : $"self-test FAILED: {right} of 7 found, {wrong} false");
    return ok ? 0 : 1;
}
