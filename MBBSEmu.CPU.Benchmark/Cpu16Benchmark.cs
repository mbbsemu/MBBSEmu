using Iced.Intel;
using MBBSEmu.Memory;
using System;
using System.IO;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.CPU.Benchmark
{
    /// <summary>
    ///     Benchmark workloads for the 16-bit CpuCore, on protected mode or real mode memory
    /// </summary>
    internal class Cpu16Benchmark : IBenchmarkCpu
    {
        private const ushort CodeSegment = 0x1000;
        private const ushort DataSegment = 2;

        private readonly CpuCore _cpu;
        private readonly ProtectedModeMemoryCore _protectedModeMemoryCore;
        private readonly RealModeMemoryCore _realModeMemoryCore;

        public long InstructionCounter => _cpu.InstructionCounter;

        public Cpu16Benchmark(string workload, bool realMode)
        {
            IMemoryCore memoryCore;
            if (realMode)
                memoryCore = _realModeMemoryCore = new RealModeMemoryCore(logger: null);
            else
                memoryCore = _protectedModeMemoryCore = new ProtectedModeMemoryCore(null);

            _cpu = new CpuCore(logger: null);
            _cpu.Reset(memoryCore, null, null, null);
            ((ICpuRegisters)_cpu).Zero();
            _cpu.Reset();
            memoryCore.Clear();

            _cpu.Registers.CS = CodeSegment;
            _cpu.Registers.DS = DataSegment;
            _cpu.Registers.ES = DataSegment;
            _cpu.Registers.IP = 0;

            var asm = new Assembler(16);
            var data = new byte[0x2000];
            switch (workload)
            {
                case "int":
                {
                    // Counter loop: memory load, compare, branch, memory increment
                    var start = asm.CreateLabel();
                    var loop = asm.CreateLabel();
                    asm.Label(ref start);
                    asm.mov(__word_ptr[0], 1);
                    asm.Label(ref loop);
                    asm.mov(ax, __word_ptr[0]);
                    asm.cmp(ax, 0x7FFF);
                    asm.je(start);
                    asm.inc(__word_ptr[0]);
                    asm.jmp(loop);
                    break;
                }
                case "fpu":
                {
                    // x87 accumulate: [8] += [16] as doubles
                    BitConverter.GetBytes(1.0).CopyTo(data, 8);
                    BitConverter.GetBytes(0.5).CopyTo(data, 16);
                    var loop = asm.CreateLabel();
                    asm.Label(ref loop);
                    asm.fld(__qword_ptr[8]);
                    asm.fadd(__qword_ptr[16]);
                    asm.fstp(__qword_ptr[8]);
                    asm.jmp(loop);
                    break;
                }
                case "string":
                {
                    // 512-byte REP MOVSB block copy
                    var loop = asm.CreateLabel();
                    asm.Label(ref loop);
                    asm.cld();
                    asm.mov(si, 0);
                    asm.mov(di, 0x1000);
                    asm.mov(cx, 512);
                    asm.rep.movsb();
                    asm.jmp(loop);
                    break;
                }
                default:
                    throw new ArgumentException($"Unknown workload {workload}, expected int, fpu or string");
            }

            CreateCodeSegment(asm);
            CreateDataSegment(data);
        }

        public void Run(long instructions) => _cpu.Run(instructions);

        private void CreateCodeSegment(Assembler asm)
        {
            var stream = new MemoryStream();
            asm.Assemble(new StreamCodeWriter(stream), 0);
            var byteCode = stream.ToArray();

            if (_realModeMemoryCore != null)
            {
                _realModeMemoryCore.SetArray(CodeSegment, 0, byteCode);
                return;
            }

            if (!_protectedModeMemoryCore.HasSegment(CodeSegment))
                _protectedModeMemoryCore.AddSegment(CodeSegment);
            _protectedModeMemoryCore.SetArray(CodeSegment, 0, byteCode);

            //Decode the Segment
            var instructionList = new InstructionList();
            var decoder = Decoder.Create(16, new ByteArrayCodeReader(byteCode));
            decoder.IP = 0x0;
            while (decoder.IP < (ulong)byteCode.Length)
                decoder.Decode(out instructionList.AllocUninitializedElement());

            _protectedModeMemoryCore.AddSegment(CodeSegment, instructionList);
        }

        private void CreateDataSegment(ReadOnlySpan<byte> data)
        {
            if (_realModeMemoryCore != null)
            {
                _realModeMemoryCore.SetArray(DataSegment, 0, data);
                return;
            }

            _protectedModeMemoryCore.AddSegment(DataSegment);
            _protectedModeMemoryCore.SetArray(DataSegment, 0, data);
        }
    }
}
