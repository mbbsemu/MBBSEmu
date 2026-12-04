using FluentAssertions;
using Iced.Intel;
using MBBSEmu.Memory;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_CMPXCHG_Tests : Cpu32TestBase
    {
        [Fact]
        public void FsTeb_And_LockCmpxchg()
        {
            var asm = new Assembler(32);
            asm.db(0x64, 0xA1, 0x18, 0x00, 0x00, 0x00); // mov eax, dword ptr fs:[0x18] (TEB self pointer)
            asm.mov(ecx, __dword_ptr[eax + 4]); // StackBase
            asm.mov(edx, DataBase);
            asm.mov(__dword_ptr[edx], 10);
            asm.mov(eax, 10);
            asm.mov(ebx, 42);
            asm.@lock.cmpxchg(__dword_ptr[edx], ebx);
            asm.ret();

            AssembleAndRun(asm);

            mbbsEmuCpuCore32.Registers.ECX.Should().Be(Flat32MemoryCore.STACK_TOP);
            mbbsEmuCpuCore32.Registers.ZeroFlag.Should().BeTrue();
            mbbsEmuFlatMemoryCore.GetDWord32(DataBase).Should().Be(42u);
        }
    }
}
