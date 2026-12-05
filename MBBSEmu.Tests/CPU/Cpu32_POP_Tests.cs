using FluentAssertions;
using Iced.Intel;
using MBBSEmu.Memory;
using System;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_POP_Tests : Cpu32TestBase
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PopToUnmappedMemory_LeavesEspAndEipOnTheInstruction(bool useTick)
        {
            var asm = new Assembler(32);
            asm.push(0x1234);
            asm.mov(ecx, 0x50000000);   // unmapped
            asm.pop(__dword_ptr[ecx]);
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            var espBeforePop = mbbsEmuCpuCore32.Registers.ESP - 4;

            Action run = () =>
            {
                if (useTick)
                    while (!mbbsEmuCpuCore32.Registers.Halt) mbbsEmuCpuCore32.Tick();
                else
                    mbbsEmuCpuCore32.Run();
            };

            run.Should().Throw<AccessViolationException>();
            mbbsEmuCpuCore32.Registers.ESP.Should().Be(espBeforePop);
            mbbsEmuCpuCore32.Registers.EIP.Should().Be(CodeBase + 10); // push imm32 (5) + mov ecx, imm32 (5)
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PopToEspRelativeMemory_UsesIncrementedEsp(bool useTick)
        {
            var asm = new Assembler(32);
            asm.push(0x11111111);
            asm.push(0x22222222);
            asm.pop(__dword_ptr[esp]); // address computed after ESP += 4: overwrites the 0x11111111 slot
            asm.pop(eax);
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            if (useTick)
                while (!mbbsEmuCpuCore32.Registers.Halt) mbbsEmuCpuCore32.Tick();
            else
                mbbsEmuCpuCore32.Run();

            mbbsEmuCpuCore32.Registers.EAX.Should().Be(0x22222222u);
        }
    }
}
