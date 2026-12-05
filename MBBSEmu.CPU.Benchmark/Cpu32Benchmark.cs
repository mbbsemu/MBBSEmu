using Iced.Intel;
using MBBSEmu.Memory;
using System;
using System.IO;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.CPU.Benchmark
{
    /// <summary>
    ///     Benchmark workloads for the 32-bit CpuCore32 on Flat32MemoryCore (PE32 modules)
    /// </summary>
    internal class Cpu32Benchmark : IBenchmarkCpu
    {
        private const uint CodeBase = 0x10001000;
        private const uint DataBase = 0x20001000;

        private readonly CpuCore32 _cpu;

        public long InstructionCounter => _cpu.InstructionCounter;

        public Cpu32Benchmark(string workload)
        {
            var memory = new Flat32MemoryCore(null);
            memory.EnsureRange(DataBase, 0x2000);

            var asm = new Assembler(32);
            switch (workload)
            {
                case "int":
                {
                    // Counter loop: memory load, compare, branch, memory increment
                    var start = asm.CreateLabel();
                    var loop = asm.CreateLabel();
                    asm.Label(ref start);
                    asm.mov(__dword_ptr[DataBase], 1);
                    asm.Label(ref loop);
                    asm.mov(eax, __dword_ptr[DataBase]);
                    asm.cmp(eax, 0x7FFF);
                    asm.je(start);
                    asm.inc(__dword_ptr[DataBase]);
                    asm.jmp(loop);
                    break;
                }
                case "fpu":
                {
                    // x87 accumulate: [8] += [16] as doubles
                    memory.SetQWord32(DataBase + 8, BitConverter.DoubleToUInt64Bits(1.0));
                    memory.SetQWord32(DataBase + 16, BitConverter.DoubleToUInt64Bits(0.5));
                    var loop = asm.CreateLabel();
                    asm.Label(ref loop);
                    asm.fld(__qword_ptr[DataBase + 8]);
                    asm.fadd(__qword_ptr[DataBase + 16]);
                    asm.fstp(__qword_ptr[DataBase + 8]);
                    asm.jmp(loop);
                    break;
                }
                case "string":
                {
                    // 512-byte REP MOVSB block copy
                    var loop = asm.CreateLabel();
                    asm.Label(ref loop);
                    asm.cld();
                    asm.mov(esi, DataBase);
                    asm.mov(edi, DataBase + 0x1000);
                    asm.mov(ecx, 512);
                    asm.rep.movsb();
                    asm.jmp(loop);
                    break;
                }
                default:
                    throw new ArgumentException($"Unknown workload {workload}, expected int, fpu or string");
            }

            var stream = new MemoryStream();
            asm.Assemble(new StreamCodeWriter(stream), CodeBase);
            var byteCode = stream.ToArray();
            memory.EnsureRange(CodeBase, (uint)byteCode.Length + 64);
            memory.SetBytes32(CodeBase, byteCode);

            _cpu = new CpuCore32(logger: null);
            _cpu.Reset(memory, null, null, null);
            _cpu.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            _cpu.Registers.EIP = CodeBase;
        }

        public void Run(long instructions) => _cpu.Run(instructions);
    }
}
