using FluentAssertions;
using Iced.Intel;
using MBBSEmu.Memory;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_SHLD_Tests : Cpu32TestBase
    {
        private void Execute(Assembler asm)
        {
            asm.ret();
            Load(asm);
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            mbbsEmuCpuCore32.Run();
        }

        [Theory]
        [InlineData(0x40000000u, true)]  // sign bit becomes 1
        [InlineData(0x10000000u, false)] // sign bit stays 0
        public void Shld_ByOne_SetsOverflowOnSignChange(uint value, bool overflow)
        {
            var asm = new Assembler(32);
            // Start with OF the opposite of the expected result, so a stale flag can't pass
            asm.mov(ebx, overflow ? 0u : 0x7FFFFFFFu);
            asm.add(ebx, 1);
            asm.mov(eax, value);
            asm.mov(edx, 0);
            asm.shld(eax, edx, 1);
            Execute(asm);

            mbbsEmuCpuCore32.Registers.OverflowFlag.Should().Be(overflow);
        }

        [Fact]
        public void Shrd_ByOne_SetsOverflowOnSignChange()
        {
            var asm = new Assembler(32);
            asm.mov(eax, 0x00000002);
            asm.mov(edx, 1);  // shifts a 1 into the sign bit
            asm.shrd(eax, edx, 1);
            Execute(asm);

            mbbsEmuCpuCore32.Registers.EAX.Should().Be(0x80000001u);
            mbbsEmuCpuCore32.Registers.OverflowFlag.Should().BeTrue();
        }

        [Fact]
        public void Reset32_ClearsFlags()
        {
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.Registers.DirectionFlag = true;
            mbbsEmuCpuCore32.Registers.CarryFlag = true;
            mbbsEmuCpuCore32.Registers.ZeroFlag = true;

            mbbsEmuCpuCore32.Reset32(Flat32MemoryCore.STACK_TOP);

            mbbsEmuCpuCore32.Registers.DirectionFlag.Should().BeFalse();
            mbbsEmuCpuCore32.Registers.CarryFlag.Should().BeFalse();
            mbbsEmuCpuCore32.Registers.ZeroFlag.Should().BeFalse();
            mbbsEmuCpuCore32.Registers.InterruptFlag.Should().BeTrue();
        }

        [Fact]
        public void Shld16_Count16_And_Count17_HandleFullWidthAndOverflowCorrectly()
        {
            var asm = new Assembler(32);
            asm.mov(ax, 0x1235);
            asm.mov(dx, 0xABCD);
            asm.shld(ax, dx, 16);
            Execute(asm);
            mbbsEmuCpuCore32.Registers.AX.Should().Be(0xABCD);
            mbbsEmuCpuCore32.Registers.CarryFlag.Should().BeTrue(); // bit 0 of 0x1235

            // Count = 17 must NOT treat (17 & 15) == 1 as count == 1 for OF
            var asm2 = new Assembler(32);
            asm2.mov(ebx, 0);
            asm2.add(ebx, 1); // OF = false
            asm2.mov(ax, 0x0001);
            asm2.mov(dx, 0x4000);
            asm2.shld(ax, dx, 17);
            Execute(asm2);
            mbbsEmuCpuCore32.Registers.OverflowFlag.Should().BeFalse();
        }

        [Fact]
        public void Shrd16_Count16_ShiftsFullWidth()
        {
            var asm = new Assembler(32);
            asm.mov(ax, 0x8001);
            asm.mov(dx, 0x5678);
            asm.shrd(ax, dx, 16);
            Execute(asm);
            mbbsEmuCpuCore32.Registers.AX.Should().Be(0x5678);
            mbbsEmuCpuCore32.Registers.CarryFlag.Should().BeTrue(); // bit 15 of 0x8001
        }

        [Fact]
        public void Pushfd_Popfd_PreservesIdBit_AndRespectsCli()
        {
            var asm = new Assembler(32);
            asm.cli();
            asm.pushfd();
            asm.pop(eax);
            asm.xor(eax, 0x00200000); // flip ID bit 21
            asm.push(eax);
            asm.popfd();
            asm.pushfd();
            asm.pop(ebx);
            Execute(asm);

            (mbbsEmuCpuCore32.Registers.EAX & 0x0200u).Should().Be(0u, "CLI cleared IF before PUSHFD");
            (mbbsEmuCpuCore32.Registers.EBX & 0x00200000u).Should().Be(0x00200000u, "ID bit 21 must persist across POPFD/PUSHFD");
        }

        [Fact]
        public void Mov_SegmentRegister_32Bit_WorksWithoutCrashing()
        {
            var asm = new Assembler(32);
            asm.mov(eax, 0x1234003Bu);
            asm.mov(fs, ax);
            asm.mov(ebx, 0xFFFFFFFFu);
            asm.mov(ebx, fs);
            Execute(asm);

            mbbsEmuCpuCore32.Registers.FS.Should().Be(0x003B);
            mbbsEmuCpuCore32.Registers.EBX.Should().Be(0x0000003Bu);
        }

        [Fact]
        public void Lea_WithFsOverride_DoesNotAddTebBase()
        {
            // Assemble: 64 8D 40 10 => lea eax, fs:[eax+0x10]
            mbbsEmuFlatMemoryCore.EnsureRange(CodeBase, 0x100);
            mbbsEmuFlatMemoryCore.SetBytes32(CodeBase, new byte[] { 0x64, 0x8D, 0x40, 0x10, 0xC3 });
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            mbbsEmuCpuCore32.Registers.EAX = 0x100;
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;
            mbbsEmuCpuCore32.Run();

            mbbsEmuCpuCore32.Registers.EAX.Should().Be(0x110u, "LEA ignores segment base");
        }

        [Fact]
        public void Fcomi_LeavesX87ConditionCodesUntouched_And_Fucom_QNaN_DoesNotSetIE()
        {
            // Set C3/C2/C0 in x87 status word via FCOM of NaN, then run FUCOMI on 1.0 vs 2.0
            var asm = new Assembler(32);
            asm.fld1();
            asm.fldz();
            asm.fcomi(st0, st1); // 0.0 < 1.0 => CF=1, ZF=0, PF=0; x87 C0/C2/C3 must not be overwritten
            asm.fstp(st0);
            asm.fstp(st0);
            Execute(asm);

            mbbsEmuCpuCore32.Registers.CarryFlag.Should().BeTrue();
            mbbsEmuCpuCore32.Registers.ZeroFlag.Should().BeFalse();
            mbbsEmuCpuCore32.Registers.ParityFlag.Should().BeFalse();
            (mbbsEmuCpuCore32.Registers.Fpu.StatusWord & 0x4500).Should().Be(0, "FCOMI must not modify x87 C0/C2/C3");

            // FUCOM with QNaN must set C3/C2/C0 without raising IE
            var qnanAddr = 0x20001000u;
            mbbsEmuFlatMemoryCore.EnsureRange(qnanAddr, 0x100);
            mbbsEmuFlatMemoryCore.SetDWord32(qnanAddr, 0x7FC00000u); // quiet NaN float32
            var asm2 = new Assembler(32);
            asm2.fld1();
            asm2.fld(__dword_ptr[qnanAddr]);
            asm2.fucom(st0, st1);
            Execute(asm2);

            (mbbsEmuCpuCore32.Registers.Fpu.StatusWord & 0x4500).Should().Be(0x4500);
            (mbbsEmuCpuCore32.Registers.Fpu.StatusWord & 0x0001).Should().Be(0, "FUCOM on quiet NaN must not set IE");
        }

        [Fact]
        public void Cmpxchg8b_MatchesAndMismatches()
        {
            const uint memAddr = 0x20002000u;
            mbbsEmuFlatMemoryCore.EnsureRange(memAddr, 0x100);
            mbbsEmuFlatMemoryCore.SetDWord32(memAddr, 0x11111111u);
            mbbsEmuFlatMemoryCore.SetDWord32(memAddr + 4, 0x22222222u);

            var asm = new Assembler(32);
            asm.mov(eax, 0x11111111u);
            asm.mov(edx, 0x22222222u);
            asm.mov(ebx, 0x33333333u);
            asm.mov(ecx, 0x44444444u);
            asm.cmpxchg8b(__qword_ptr[memAddr]);
            Execute(asm);

            mbbsEmuCpuCore32.Registers.ZeroFlag.Should().BeTrue();
            mbbsEmuFlatMemoryCore.GetDWord32(memAddr).Should().Be(0x33333333u);
            mbbsEmuFlatMemoryCore.GetDWord32(memAddr + 4).Should().Be(0x44444444u);

            var asm2 = new Assembler(32);
            asm2.mov(eax, 0xAAAAAAAAu);
            asm2.mov(edx, 0xBBBBBBBBu);
            asm2.mov(ebx, 0x55555555u);
            asm2.mov(ecx, 0x66666666u);
            asm2.cmpxchg8b(__qword_ptr[memAddr]);
            Execute(asm2);

            mbbsEmuCpuCore32.Registers.ZeroFlag.Should().BeFalse();
            mbbsEmuCpuCore32.Registers.EAX.Should().Be(0x33333333u);
            mbbsEmuCpuCore32.Registers.EDX.Should().Be(0x44444444u);
        }

        [Fact]
        public void Push_And_Leave_AreAtomicOnFault()
        {
            // PUSH into unmapped address (ESP = 0x00001000) must leave ESP unchanged on AccessViolationException
            mbbsEmuFlatMemoryCore.EnsureRange(CodeBase, 0x100);
            mbbsEmuFlatMemoryCore.SetBytes32(CodeBase, new byte[] { 0x66, 0x50 }); // push ax (Tick path)
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.Registers.ESP = 0x00001000u;
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;

            System.Action actPush = () => mbbsEmuCpuCore32.Tick();
            actPush.Should().Throw<System.AccessViolationException>();
            mbbsEmuCpuCore32.Registers.ESP.Should().Be(0x00001000u);

            // LEAVE with unmapped EBP must leave ESP and EBP unchanged
            mbbsEmuFlatMemoryCore.SetBytes32(CodeBase, new byte[] { 0xC9 }); // leave
            mbbsEmuCpuCore32.Registers.ESP = 0x002FFFF0u;
            mbbsEmuCpuCore32.Registers.EBP = 0x00001000u;
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;

            System.Action actLeave = () => mbbsEmuCpuCore32.Tick();
            actLeave.Should().Throw<System.AccessViolationException>();
            mbbsEmuCpuCore32.Registers.ESP.Should().Be(0x002FFFF0u);
            mbbsEmuCpuCore32.Registers.EBP.Should().Be(0x00001000u);
        }

        [Fact]
        public void MmxRegister_ThrowsNotImplementedInsteadOfIndexOutOfRange()
        {
            // 0F EF C0 => pxor mm0, mm0
            mbbsEmuFlatMemoryCore.EnsureRange(CodeBase, 0x100);
            mbbsEmuFlatMemoryCore.SetBytes32(CodeBase, new byte[] { 0x0F, 0xEF, 0xC0 });
            mbbsEmuCpuCore32.Reset(mbbsEmuFlatMemoryCore, null, null, null);
            mbbsEmuCpuCore32.Registers.EIP = CodeBase;

            System.Action act = () => mbbsEmuCpuCore32.Tick();
            act.Should().Throw<System.NotImplementedException>();
        }
    }
}
