using FluentAssertions;
using Iced.Intel;
using MBBSEmu.CPU;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using System;
using System.IO;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.Memory
{
    public class Flat32DecodeCache_Tests : TestBase
    {
        private const uint CodeBase = 0x10001000;
        private readonly Flat32MemoryCore _memory = new(new MessageLogger());

        private byte[] Assemble(System.Action<Assembler> build, uint address = CodeBase)
        {
            var asm = new Assembler(32);
            build(asm);
            var ms = new MemoryStream();
            asm.Assemble(new StreamCodeWriter(ms), address);
            return ms.ToArray();
        }

        private uint Run()
        {
            var cpu = new CpuCore32(new MessageLogger());
            cpu.Reset(_memory, null, null, null);
            cpu.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            cpu.Registers.EIP = CodeBase;
            cpu.Run();
            return cpu.Registers.EAX;
        }

        [Fact]
        public void CachedInstruction_IsReused()
        {
            _memory.EnsureRange(CodeBase, 0x100);
            _memory.SetBytes32(CodeBase, Assemble(a => { a.mov(eax, 1); a.ret(); }));

            var first = _memory.GetInstruction32(CodeBase);
            var second = _memory.GetInstruction32(CodeBase);

            second.Should().Be(first);
            first.Mnemonic.Should().Be(Mnemonic.Mov);
        }

        [Theory]
        [InlineData(0)] // SetBytes32
        [InlineData(1)] // SetDWord32 on the immediate
        [InlineData(2)] // SetByte32 on the immediate
        [InlineData(3)] // FillBytes32
        public void WriteToCode_InvalidatesCache(int writeKind)
        {
            _memory.EnsureRange(CodeBase, 0x100);
            _memory.SetBytes32(CodeBase, Assemble(a => { a.mov(eax, 1); a.ret(); }));
            Run().Should().Be(1u);

            // mov eax, imm32 is B8 xx xx xx xx: patch the immediate
            switch (writeKind)
            {
                case 0: _memory.SetBytes32(CodeBase, Assemble(a => { a.mov(eax, 2); a.ret(); })); break;
                case 1: _memory.SetDWord32(CodeBase + 1, 2); break;
                case 2: _memory.SetByte32(CodeBase + 1, 2); break;
                case 3: _memory.FillBytes32(CodeBase + 1, 1, 2); break;
            }

            Run().Should().Be(2u);
        }

        [Fact]
        public void WriteIntoNextSubpage_InvalidatesInstructionThatRunsIntoIt()
        {
            // mov eax, imm32 starting 2 bytes before a 4KB boundary: its immediate lies in the next subpage
            const uint address = 0x10001FFE;
            _memory.EnsureRange(0x10000000, 0x10000);
            _memory.SetBytes32(address, Assemble(a => { a.mov(eax, 1); a.ret(); }, address));
            _memory.GetInstruction32(address).Immediate32.Should().Be(1u);

            _memory.SetDWord32(address + 1, 7); // crosses into 0x10002000

            _memory.GetInstruction32(address).Immediate32.Should().Be(7u);

            _memory.SetByte32(0x10002001, 9); // immediate byte 2, in the next subpage only
            _memory.GetInstruction32(address).Immediate32.Should().Be(0x00090007u);
        }

        [Theory]
        [InlineData(0)] // SetBytes32
        [InlineData(1)] // FillBytes32
        [InlineData(2)] // CopyBytes32
        public void WriteSpanningSeveralPages_InvalidatesCodeInTheMiddlePage(int writeKind)
        {
            // Code cached in page 0x1001; the write starts in 0x1000 and ends in 0x1002, neither of which holds code
            const uint code = 0x10010100;
            _memory.EnsureRange(0x10000000, 0x30000);
            _memory.EnsureRange(0x20000000, 0x30000);
            _memory.SetBytes32(code, Assemble(a => { a.mov(eax, 1); a.ret(); }, code));
            _memory.GetInstruction32(code).Immediate32.Should().Be(1u);

            const uint start = 0x1000F000;
            const int length = 0x12000; // through 0x10021000
            var replacement = new byte[length];
            Assemble(a => { a.mov(eax, 2); a.ret(); }, code).CopyTo(replacement, (int)(code - start));
            switch (writeKind)
            {
                case 0:
                    _memory.SetBytes32(start, replacement);
                    break;
                case 1:
                    _memory.FillBytes32(start, length, 0x90); // NOPs
                    break;
                default:
                    _memory.SetBytes32(0x2000F000, replacement);
                    _memory.CopyBytes32(start, 0x2000F000, length);
                    break;
            }

            var ins = _memory.GetInstruction32(code);
            if (writeKind == 1)
                ins.Mnemonic.Should().Be(Mnemonic.Nop);
            else
                ins.Immediate32.Should().Be(2u);
        }

        [Fact]
        public void SelfModifyingCode_SeesNewInstruction()
        {
            _memory.EnsureRange(CodeBase, 0x100);
            var target = CodeBase + 0x40;
            _memory.SetBytes32(target, Assemble(a => { a.mov(eax, 1); a.ret(); }, target));

            // call target (caches it), patch its immediate to 5 with a store, call it again
            _memory.SetBytes32(CodeBase, Assemble(a =>
            {
                a.mov(edx, target);
                a.call(edx);
                a.mov(__dword_ptr[target + 1], 5);
                a.call(edx);
                a.ret();
            }));

            Run().Should().Be(5u);
        }

        [Fact]
        public void Clear_DropsCache()
        {
            _memory.EnsureRange(CodeBase, 0x100);
            _memory.SetBytes32(CodeBase, Assemble(a => { a.mov(eax, 1); a.ret(); }));
            _memory.GetInstruction32(CodeBase);

            _memory.Clear();
            _memory.EnsureRange(CodeBase, 0x100);
            _memory.SetBytes32(CodeBase, Assemble(a => { a.mov(eax, 3); a.ret(); }));

            Run().Should().Be(3u);
        }

        [Fact]
        public void DecodeStraddlingUnmappedPage_DoesNotCacheInvalidInstruction()
        {
            // Place a 5-byte `mov eax, 0x12345678` starting 2 bytes before an unmapped page boundary
            const uint addr = 0x1000FFFE;
            _memory.EnsureRange(0x10000000, 0x10000);
            var bytes = Assemble(a => { a.mov(eax, 0x12345678); }, addr);
            _memory.SetBytes32(addr, bytes.AsSpan(0, 2));

            var invalid = _memory.GetInstruction32(addr);
            invalid.IsInvalid.Should().BeTrue();

            // Now map the next page and write the remaining 3 bytes; decoding must succeed rather than return cached INVALID
            _memory.EnsureRange(0x10010000, 0x10000);
            _memory.SetBytes32(0x10010000, bytes.AsSpan(2));
            var valid = _memory.GetInstruction32(addr);
            valid.IsInvalid.Should().BeFalse();
            valid.Mnemonic.Should().Be(Mnemonic.Mov);
            valid.Immediate32.Should().Be(0x12345678u);
        }

        [Fact]
        public void Recompile_WhenBytesBecomeInvalid_ClearsStaleCachedEntry()
        {
            _memory.EnsureRange(CodeBase, 0x100);
            _memory.SetByte32(CodeBase, 0x90); // NOP
            _memory.GetInstruction(0x1000, 0x1000).Mnemonic.Should().Be(Mnemonic.Nop);

            // Mutate via direct page span (bypassing SetByte32 invalidation) to an invalid 32-bit encoding
            var span = _memory.VirtualToPhysical(0x1000, 0x1000);
            span[0] = 0xFE;
            span[1] = 0xF8;

            _memory.Recompile(0x1000, 0x1000).IsInvalid.Should().BeTrue();
            _memory.GetInstruction(0x1000, 0x1000).IsInvalid.Should().BeTrue("Recompile must evict stale cached NOP");
        }

        [Fact]
        public void WriteWrapping4GB_InvalidatesLowPageDecodeCache()
        {
            _memory.EnsurePage(0x0000);
            _memory.EnsurePage(0xFFFF);
            _memory.SetBytes32(0x00000000, Assemble(a => { a.mov(eax, 1); }, 0));
            _memory.GetInstruction32(0x00000000).Immediate32.Should().Be(1u);

            var data = new byte[0x2000];
            Assemble(a => { a.mov(eax, 2); }, 0).CopyTo(data, 0x1000);
            _memory.SetBytes32(0xFFFFF000u, data);

            _memory.GetInstruction32(0x00000000).Immediate32.Should().Be(2u);
        }

        [Fact]
        public void CallThroughNullPointer_IsAnAccessViolation()
        {
            _memory.EnsureRange(CodeBase, 0x100);
            _memory.SetBytes32(CodeBase, Assemble(a => { a.xor(eax, eax); a.call(eax); a.ret(); }));

            Action run = () => Run();
            run.Should().Throw<AccessViolationException>().WithMessage("*0x00000000*");
        }

        [Fact]
        public void InstructionRunningIntoUnmappedPage_IsAnAccessViolation()
        {
            const uint addr = 0x1000FFFE;
            _memory.EnsureRange(0x10000000, 0x10000);
            var bytes = Assemble(a => { a.mov(eax, 0x12345678); }, addr);
            _memory.SetBytes32(addr, bytes.AsSpan(0, 2)); // the rest would be in the unmapped next page

            var cpu = new CpuCore32(new MessageLogger());
            cpu.Reset(_memory, null, null, null);
            cpu.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            cpu.Registers.EIP = addr;
            Action run = () => cpu.Run();
            run.Should().Throw<AccessViolationException>();
        }

        [Fact]
        public void UnsupportedOpcode_IsStillReportedAsUnimplemented()
        {
            _memory.EnsureRange(CodeBase, 0x100);
            _memory.SetBytes32(CodeBase, new byte[] { 0x0F, 0x0B }); // UD2
            Action run = () => Run();
            run.Should().Throw<NotImplementedException>();
        }

        [Fact]
        public void UnsupportedOpcode_NextToAnUnmappedPage_IsStillUnimplemented()
        {
            const uint addr = 0x1000FFFE; // UD2 fills the page's last two bytes; the next page is unmapped
            _memory.EnsureRange(0x10000000, 0x10000);
            _memory.SetBytes32(addr, new byte[] { 0x0F, 0x0B });

            var cpu = new CpuCore32(new MessageLogger());
            cpu.Reset(_memory, null, null, null);
            cpu.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            cpu.Registers.EIP = addr;
            Action run = () => cpu.Run();
            run.Should().Throw<NotImplementedException>("the opcode's bytes were all mapped");
        }
}
}
