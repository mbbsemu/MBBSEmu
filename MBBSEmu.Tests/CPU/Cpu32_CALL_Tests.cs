using FluentAssertions;
using Iced.Intel;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace MBBSEmu.Tests.CPU
{
    public class Cpu32_CALL_Tests : Cpu32TestBase
    {
        [Fact]
        public void VirtualThunk_CdeclAndStdcall()
        {
            var cdeclThunk = mbbsEmuFlatMemoryCore.AllocateThunk();
            var stdcallThunk = mbbsEmuFlatMemoryCore.AllocateThunk();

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

            Load(asm);
            var cpu = mbbsEmuCpuCore32;
            var mem = mbbsEmuFlatMemoryCore;
            cpu.Reset(mem, null, null, null);
            cpu.SetExternal32Delegate(thunk =>
            {
                var a = mem.GetDWord32(cpu.Registers.ESP + 4);
                var b = mem.GetDWord32(cpu.Registers.ESP + 8);
                if (thunk == cdeclThunk)
                {
                    cpu.Registers.EAX = a + b;
                    return 0; // cdecl
                }
                if (thunk == stdcallThunk)
                {
                    cpu.Registers.EAX = a * b;
                    return 8; // stdcall cleans 2 args
                }
                return 0;
            });

            var espBefore = cpu.Registers.ESP;
            Start();

            cpu.Registers.EAX.Should().Be(72u);
            cpu.Registers.ESP.Should().Be(espBefore);
        }
    }
}
