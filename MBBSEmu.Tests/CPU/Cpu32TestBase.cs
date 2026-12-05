using Iced.Intel;
using MBBSEmu.CPU;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using System.IO;

namespace MBBSEmu.Tests.CPU
{
    /// <summary>
    ///     Base class for 32-bit (PE32 / flat memory) CPU tests: assembles 32-bit code with Iced,
    ///     loads it into a Flat32MemoryCore and runs it on a CpuCore32
    /// </summary>
    public abstract class Cpu32TestBase : TestBase
    {
        private protected const uint CodeBase = 0x10001000;
        private protected const uint DataBase = 0x20001000;

        private protected readonly IMessageLogger logger = new MessageLogger();
        private protected readonly Flat32MemoryCore mbbsEmuFlatMemoryCore;
        private protected readonly CpuCore32 mbbsEmuCpuCore32;

        protected Cpu32TestBase()
        {
            mbbsEmuFlatMemoryCore = new Flat32MemoryCore(logger);
            mbbsEmuFlatMemoryCore.EnsurePage((ushort)(DataBase >> 16));
            mbbsEmuCpuCore32 = new CpuCore32(logger);
        }

        /// <summary>
        ///     Assembles the code at CodeBase, resets the CPU with a halt sentinel return address and runs it
        /// </summary>
        private protected void AssembleAndRun(Assembler asm)
        {
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            Start();
        }

        /// <summary>
        ///     Assembles the code at CodeBase into memory without resetting or running the CPU
        /// </summary>
        private protected void Load(Assembler asm)
        {
            var ms = new MemoryStream();
            asm.Assemble(new StreamCodeWriter(ms), CodeBase);
            var bytes = ms.ToArray();
            mbbsEmuFlatMemoryCore.EnsureRange(CodeBase, (uint)bytes.Length + 64);
            mbbsEmuFlatMemoryCore.SetBytes32(CodeBase, bytes);
        }

        /// <summary>
        ///     Pushes the halt sentinel and runs from CodeBase
        /// </summary>
        private protected void Start()
        {
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            mbbsEmuCpuCore32.Run();
        }
    }
}
