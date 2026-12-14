using System.Diagnostics;
using System.Globalization;
using Sim;

// A deterministic 1-D simulation: bodies move, bounce off walls, sometimes collide.
// Prints ground-truth aggregates so tests can compare them with what a trace recorded.
int steps = args.Length > 0 ? int.Parse(args[0]) : 100_000;
var sw = Stopwatch.StartNew();
var r = new World(seed: 42).Run(steps);
sw.Stop();
var inv = CultureInfo.InvariantCulture;
Console.WriteLine($"steps={steps}");
Console.WriteLine($"moves={r.Moves}");
Console.WriteLine($"x_sum={r.XSum.ToString("R", inv)}");
Console.WriteLine($"contacts={r.Contacts}");
Console.WriteLine($"contact_count_sum={r.ContactCountSum}");
Console.WriteLine($"momentum={r.Momentum.ToString(inv)}");
Console.WriteLine($"kernel_checksum={r.KernelChecksum.ToString("R", inv)}");
Console.WriteLine($"elapsed_ms={sw.Elapsed.TotalMilliseconds.ToString("F1", inv)}");

namespace Sim
{
    public enum Material { Rock, Ice, Rubber }

    public sealed class Contact
    {
        public int Count;
        public decimal Impulse;
        public Material Material;
        public string? Note;   // stays null: exercises null handling
    }

    public static class SimClock
    {
        public static DateTime Now { get; internal set; }
        public static long Step;
    }

    public sealed class Body(string name)
    {
        public string Name { get; } = name;
        private double _x;
        private double _velocity = 1;
        public long Moves { get; private set; }
        public double X => _x;

        /// <summary>Never called by the simulation (used to test a trace that never fires).</summary>
        public void Reset(double x) => _velocity = x;

        public void Advance(double dx)
        {
            _x = Math.Clamp(_x + dx * _velocity, -100, 100);
            if (Math.Abs(_x) >= 100) _velocity = -_velocity;
            Moves++;
        }
    }

    public struct Stats
    {
        public double Mean;
        public int Count;
    }

    public sealed class Tracker
    {
        private Stats _stats;          // struct field: its members are written through its address
        private int _balance;
        public decimal Momentum { get; private set; }
        public int Contacts { get; private set; }
        public long ContactCountSum { get; private set; }

        public double Observe(double x)
        {
            _stats.Mean = _stats.Count == 0 ? x : _stats.Mean + 0.05 * (x - _stats.Mean);
            _stats.Count++;
            return x - _stats.Mean;
        }

        public void OnContact(Contact contact)
        {
            Contacts++;
            ContactCountSum += contact.Count;
            int signed = contact.Material == Material.Rock ? contact.Count : -contact.Count;
            _balance += signed;
            Momentum -= signed * contact.Impulse;
        }
    }

    public readonly record struct RunResult(long Moves, double XSum, int Contacts, long ContactCountSum, decimal Momentum, double KernelChecksum);

    public sealed class World(int seed)
    {
        private readonly Random _rng = new(seed);

        public RunResult Run(int steps)
        {
            var bodies = new[] { new Body("alpha"), new Body("beta") };
            var tracker = new Tracker();
            var window = new double[256];
            double checksum = 0, xSum = 0;
            long moves = 0;
            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            for (int t = 0; t < steps; t++)
            {
                SimClock.Step = t;
                SimClock.Now = start.AddTicks(t * 1000L);
                var body = bodies[t & 1];
                body.Advance((_rng.NextDouble() - 0.5) * 0.5);
                moves++;
                xSum += body.X;

                // The compute part: an untraced kernel over a rolling window.
                window[t & 255] = body.X;
                double acc = 0;
                for (int k = 0; k < window.Length; k++) acc += window[k] * (k + 1);
                checksum += acc * 1e-9;

                double deviation = tracker.Observe(body.X);
                if (Math.Abs(deviation) > 0.6 && (t % 7) == 0)
                {
                    tracker.OnContact(new Contact
                    {
                        Count = 1 + _rng.Next(5),
                        Impulse = (decimal)Math.Round(body.X, 2),
                        Material = deviation > 0 ? Material.Ice : Material.Rock,
                    });
                }
            }
            return new RunResult(moves, xSum, tracker.Contacts, tracker.ContactCountSum, tracker.Momentum, checksum);
        }
    }
}
