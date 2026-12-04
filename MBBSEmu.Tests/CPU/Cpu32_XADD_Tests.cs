using FluentAssertions;
using Iced.Intel;
using MBBSEmu.Memory;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_XADD_Tests : Cpu32TestBase
    {
        private void Execute(Assembler asm, bool useTick)
        {
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            if (useTick)
                while (!mbbsEmuCpuCore32.Registers.Halt) mbbsEmuCpuCore32.Tick();
            else
                mbbsEmuCpuCore32.Run();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Xadd_SameRegister_KeepsTheSum(bool useTick)
        {
            var asm = new Assembler(32);
            asm.mov(eax, 5);
            asm.xadd(eax, eax);
            asm.mov(ecx, 0x0307);
            asm.xadd(cl, cl);
            Execute(asm, useTick);

            mbbsEmuCpuCore32.Registers.EAX.Should().Be(10u);
            mbbsEmuCpuCore32.Registers.CL.Should().Be(14);
            mbbsEmuCpuCore32.Registers.CH.Should().Be(3);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Xadd_Memory_ExchangesAndAdds(bool useTick)
        {
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase, 40);
            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.mov(ecx, 2);
            asm.xadd(__dword_ptr[eax], ecx);
            Execute(asm, useTick);

            mbbsEmuFlatMemoryCore.GetDWord32(DataBase).Should().Be(42u);
            mbbsEmuCpuCore32.Registers.ECX.Should().Be(40u);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Xadd_MemoryUsingSourceRegisterAsBase_DoesNotClobberAddress(bool useTick)
        {
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase, 5);
            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.xadd(__dword_ptr[eax], eax);
            Execute(asm, useTick);

            mbbsEmuFlatMemoryCore.GetDWord32(DataBase).Should().Be(DataBase + 5);
            mbbsEmuCpuCore32.Registers.EAX.Should().Be(5u);
        }

        [Fact]
        public void Xchg_MemoryUsingSourceRegisterAsBase_DoesNotClobberAddress()
        {
            mbbsEmuFlatMemoryCore.SetDWord32(DataBase, 0x12345678u);
            var asm = new Assembler(32);
            asm.mov(eax, DataBase);
            asm.xchg(__dword_ptr[eax], eax);
            Execute(asm, useTick: true);

            mbbsEmuFlatMemoryCore.GetDWord32(DataBase).Should().Be(DataBase);
            mbbsEmuCpuCore32.Registers.EAX.Should().Be(0x12345678u);
        }
    }
}
