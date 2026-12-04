using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace MBBSEmu.CPU.Benchmark
{
    /// <summary>
    ///     CPU throughput benchmark for the 16-bit (CpuCore) and 32-bit (CpuCore32) x86 cores.
    ///
    ///     Usage:
    ///       MBBSEmu.CPU.Benchmark [-cpu 16|32] [-workload int|fpu|string] [-realmode]
    ///                             [-seconds N] [-warmup N]
    ///
    ///     Without -seconds it prints instructions per second once a second until a key is pressed.
    ///     With -seconds it runs non-interactively: warms up for -warmup seconds (default 3) so the
    ///     JIT can tier up with Dynamic PGO, measures for N seconds and prints a single RESULT line.
    ///
    ///     Note: a REP string instruction counts as one instruction, so the "string" workload's
    ///     number is only comparable against the same core.
    /// </summary>
    public static class Program
    {
        public static int Main(string[] args)
        {
            var cpu = GetArg(args, "-cpu", "16");
            var workload = GetArg(args, "-workload", "int").ToLowerInvariant();
            var realMode = args.Any(a => a.Equals("-realmode", StringComparison.OrdinalIgnoreCase) || a.Equals("-real", StringComparison.OrdinalIgnoreCase));
            var secondsArg = GetArg(args, "-seconds", null);
            var warmup = double.Parse(GetArg(args, "-warmup", "3"));

            IBenchmarkCpu benchmark = cpu switch
            {
                "16" => new Cpu16Benchmark(workload, realMode),
                "32" => new Cpu32Benchmark(workload),
                _ => throw new ArgumentException($"Unknown -cpu {cpu}, expected 16 or 32")
            };

            var isRunning = true;
            var runThread = new Thread(() =>
            {
                while (Volatile.Read(ref isRunning))
                    benchmark.Run(0x100000);
            });
            runThread.Start();

            if (secondsArg == null)
            {
                var lastCount = 0L;
                var monitor = new Thread(() =>
                {
                    while (Volatile.Read(ref isRunning))
                    {
                        Thread.Sleep(1000);
                        var current = benchmark.InstructionCounter;
                        Console.WriteLine($"Instructions Per Second: {current - lastCount}");
                        lastCount = current;
                    }
                });
                monitor.Start();
                Console.ReadKey();
                Volatile.Write(ref isRunning, false);
                return 0;
            }

            var seconds = double.Parse(secondsArg);
            Thread.Sleep(TimeSpan.FromSeconds(warmup));

            var sw = Stopwatch.StartNew();
            var startCount = benchmark.InstructionCounter;
            Thread.Sleep(TimeSpan.FromSeconds(seconds));
            var endCount = benchmark.InstructionCounter;
            sw.Stop();

            Volatile.Write(ref isRunning, false);
            runThread.Join();

            var ips = (endCount - startCount) / sw.Elapsed.TotalSeconds;
            Console.WriteLine($"RESULT cpu={cpu} workload={workload}{(realMode ? " realmode" : "")} ips={ips:F0}");
            return 0;
        }

        private static string GetArg(string[] args, string name, string defaultValue)
        {
            var i = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : defaultValue;
        }
    }

    internal interface IBenchmarkCpu
    {
        long InstructionCounter { get; }
        void Run(long instructions);
    }
}
