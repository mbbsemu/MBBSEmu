using FluentAssertions;
using Iced.Intel;
using MBBSEmu.CPU;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using System.IO;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class CpuCore32_Tests : TestBase
    {
        private readonly IMessageLogger _logger = new MessageLogger();

        private (CpuCore32 cpu, Flat32MemoryCore mem) AssembleAndLoad(Assembler asm, uint codeBase = 0x10001000)
        {
            var ms = new MemoryStream();
            asm.Assemble(new StreamCodeWriter(ms), codeBase);
            var bytes = ms.ToArray();

            var mem = new Flat32MemoryCore(_logger);
            mem.EnsureRange(codeBase, (uint)bytes.Length + 64);
            mem.SetBytes32(codeBase, bytes);

            var cpu = new CpuCore32(_logger);
            cpu.Reset(mem, null, null, null);
            cpu.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            cpu.Registers.EIP = codeBase;
            return (cpu, mem);
        }

        [Fact]
        public void Alu32_SibAddressing_And_SignExtension()
        {
            var asm = new Assembler(32);
            asm.mov(eax, 0x20001000);
            asm.mov(ecx, 3);
            asm.mov(__dword_ptr[eax + ecx * 4 + 8], 0x12345678);
            asm.mov(edx, __dword_ptr[eax + ecx * 4 + 8]);
            asm.mov(ebx, 0xFFFFFF80);
            asm.movsx(esi, bl); // -128 -> 0xFFFFFF80
            asm.movzx(edi, bl); // 0x80
            asm.imul(eax, ecx, -5); // -15
            asm.ret();

            var (cpu, mem) = AssembleAndLoad(asm);
            mem.EnsurePage(0x2000);
            cpu.Run();

            cpu.Registers.EDX.Should().Be(0x12345678u);
            cpu.Registers.ESI.Should().Be(0xFFFFFF80u);
            cpu.Registers.EDI.Should().Be(0x00000080u);
            cpu.Registers.EAX.Should().Be(unchecked((uint)-15));
        }

        [Fact]
        public void FsTeb_And_Cmpxchg()
        {
            var asm = new Assembler(32);
            asm.db(0x64, 0xA1, 0x18, 0x00, 0x00, 0x00); // mov eax, dword ptr fs:[0x18] (TEB self pointer)
            asm.mov(ecx, __dword_ptr[eax + 4]); // StackBase
            asm.mov(edx, 0x20002000);
            asm.mov(__dword_ptr[edx], 10);
            asm.mov(eax, 10);
            asm.mov(ebx, 42);
            asm.@lock.cmpxchg(__dword_ptr[edx], ebx);
            asm.ret();

            var (cpu, mem) = AssembleAndLoad(asm);
            mem.EnsurePage(0x2000);
            cpu.Run();

            cpu.Registers.ECX.Should().Be(Flat32MemoryCore.STACK_TOP);
            cpu.Registers.ZeroFlag.Should().BeTrue();
            mem.GetDWord32(0x20002000).Should().Be(42u);
        }

        [Fact]
        public void Sse2_Movdqu_Pxor_Pcmpeqb_Pmovmskb()
        {
            var asm = new Assembler(32);
            asm.mov(eax, 0x20003000);
            asm.movdqu(xmm0, __[eax]);
            asm.pxor(xmm1, xmm1);
            asm.pcmpeqb(xmm0, xmm1);
            asm.pmovmskb(edx, xmm0);
            asm.ret();

            var (cpu, mem) = AssembleAndLoad(asm);
            mem.EnsurePage(0x2000);
            // Put NUL bytes at positions 3 and 12
            var buf = new byte[16];
            for (var i = 0; i < 16; i++) buf[i] = (byte)('A' + i);
            buf[3] = 0;
            buf[12] = 0;
            mem.SetBytes32(0x20003000, buf);

            cpu.Run();

            cpu.Registers.EDX.Should().Be((1u << 3) | (1u << 12));
        }

        [Fact]
        public void VirtualThunk_CdeclAndStdcall()
        {
            var mem = new Flat32MemoryCore(_logger);
            var cdeclThunk = mem.AllocateThunk();
            var stdcallThunk = mem.AllocateThunk();

            const uint codeBase = 0x10001000;
            var asm = new Assembler(32);
            // Call cdecl(10, 20) -> returns 30; caller cleans 8 bytes
            asm.push(20);
            asm.push(10);
            asm.mov(eax, cdeclThunk);
            asm.call(eax);
            asm.add(esp, 8);
            asm.mov(esi, eax);

            // Call stdcall(7, 6) -> returns 42; callee cleans 8 bytes
            asm.push(6);
            asm.push(7);
            asm.mov(eax, stdcallThunk);
            asm.call(eax);
            asm.add(eax, esi); // 42 + 30 = 72
            asm.ret();

            var ms = new MemoryStream();
            asm.Assemble(new StreamCodeWriter(ms), codeBase);
            var bytes = ms.ToArray();
            mem.EnsureRange(codeBase, (uint)bytes.Length + 64);
            mem.SetBytes32(codeBase, bytes);

            var cpu = new CpuCore32(_logger);
            cpu.Reset(mem, null, null, null);
            cpu.SetExternal32Delegate(thunk =>
            {
                if (thunk == cdeclThunk)
                {
                    var a = mem.GetDWord32(cpu.Registers.ESP + 4);
                    var b = mem.GetDWord32(cpu.Registers.ESP + 8);
                    cpu.Registers.EAX = a + b;
                    return 0; // cdecl
                }
                if (thunk == stdcallThunk)
                {
                    var a = mem.GetDWord32(cpu.Registers.ESP + 4);
                    var b = mem.GetDWord32(cpu.Registers.ESP + 8);
                    cpu.Registers.EAX = a * b;
                    return 8; // stdcall cleans 2 args
                }
                return 0;
            });

            var espBefore = cpu.Registers.ESP;
            cpu.PushDWord(Flat32MemoryCore.HALT_SENTINEL);
            cpu.Registers.EIP = codeBase;
            cpu.Run();

            cpu.Registers.EAX.Should().Be(72u);
            cpu.Registers.ESP.Should().Be(espBefore);
        }
    }
}
