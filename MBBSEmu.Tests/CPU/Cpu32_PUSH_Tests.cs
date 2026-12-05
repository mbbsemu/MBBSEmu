using FluentAssertions;
using Iced.Intel;
using MBBSEmu.Memory;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_PUSH_Tests : Cpu32TestBase
    {
        private uint RunAndGetEspDelta(Assembler asm)
        {
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            var espBefore = mbbsEmuCpuCore32.Registers.ESP;
            mbbsEmuCpuCore32.Run();
            return espBefore + 4 - mbbsEmuCpuCore32.Registers.ESP; // +4: the halt sentinel popped by RET
        }

        [Fact]
        public void PushSegment16_ThenPopWord_Balances()
        {
            var asm = new Assembler(32);
            asm.mov(eax, 0x12345678);
            asm.db(0x66, 0x1E); // push ds (16-bit)
            asm.db(0x66, 0x58); // pop ax
            RunAndGetEspDelta(asm).Should().Be(0u);
            mbbsEmuCpuCore32.Registers.EAX.Should().Be(0x12340000u | mbbsEmuCpuCore32.Registers.DS);
        }

        [Fact]
        public void PushWord_ThenPopSegment16_Balances()
        {
            var asm = new Assembler(32);
            asm.db(0x66, 0x68, 0x34, 0x12); // push word 0x1234
            asm.db(0x66, 0x1F);             // pop ds (16-bit)
            RunAndGetEspDelta(asm).Should().Be(0u);
            mbbsEmuCpuCore32.Registers.DS.Should().Be(0x1234);
        }

        [Fact]
        public void PushSegment32_StillMovesFourBytes()
        {
            var asm = new Assembler(32);
            asm.push(ds);
            asm.pop(eax);
            RunAndGetEspDelta(asm).Should().Be(0u);
        }
    }
}
