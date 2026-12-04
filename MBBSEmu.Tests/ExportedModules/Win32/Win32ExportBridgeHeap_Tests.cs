using FluentAssertions;
using MBBSEmu.CPU;
using MBBSEmu.Disassembler;
using MBBSEmu.HostProcess.ExportedModules.Win32;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using System;
using System.Text;
using Xunit;

namespace MBBSEmu.Tests.ExportedModules.Win32
{
    /// <summary>
    ///     CRT / KERNEL32 heap and string thunks of the 32-bit export bridge, invoked with cdecl/stdcall stack arguments
    /// </summary>
    public class Win32ExportBridgeHeap_Tests : TestBase
    {
        private readonly Flat32MemoryCore _memory = new(new MessageLogger());
        private readonly CpuCore32 _cpu = new(new MessageLogger());
        private readonly Win32ExportBridge _bridge;

        public Win32ExportBridgeHeap_Tests()
        {
            _bridge = new Win32ExportBridge(null, _memory, null, null, new MessageLogger());
            _cpu.Reset(_memory, null, null, null);
        }

        /// <summary>
        ///     Calls a CRT (cdecl) or KERNEL32 (stdcall) import with the given arguments; returns EAX
        /// </summary>
        private uint Call(string name, bool kernel32, params uint[] args)
        {
            var thunk = kernel32
                ? _bridge.ResolveKernel32Import(new PEImportEntry { Name = name })
                : _bridge.ResolveCrtImport(new PEImportEntry { Name = name });

            _cpu.Reset32(Flat32MemoryCore.STACK_TOP);
            for (var i = args.Length - 1; i >= 0; i--)
                _cpu.PushDWord(args[i]);
            _cpu.PushDWord(0xDEADBEEF); // return address

            _bridge.InvokeThunk(thunk, _cpu);
            return _cpu.Registers.EAX;
        }

        private uint CString(string s)
        {
            var bytes = Encoding.Latin1.GetBytes(s + "\0");
            var ptr = _memory.Malloc((uint)bytes.Length).ToUInt32();
            _memory.SetBytes32(ptr, bytes);
            return ptr;
        }

        [Fact]
        public void Free_MakesBlockReusable()
        {
            var a = Call("malloc", false, 100);
            _memory.SetDWord32(a, 0x12345678);
            Call("free", false, a);

            var b = Call("malloc", false, 100);
            b.Should().Be(a, "a freed block of the same size class is reused");
            _memory.GetDWord32(b).Should().Be(0u, "reused heap memory is zeroed");
        }

        [Fact]
        public void HeapFree_MakesBlockReusable()
        {
            var heap = Call("GetProcessHeap", true);
            var a = Call("HeapAlloc", true, heap, 0, 64);
            Call("HeapFree", true, heap, 0, a).Should().Be(1u);
            Call("HeapAlloc", true, heap, 0, 64).Should().Be(a);
        }

        [Fact]
        public void Calloc_OverflowingSize_ReturnsNull()
        {
            Call("calloc", false, 0x10000, 0x10001).Should().Be(0u);
        }

        [Fact]
        public void Calloc_ReturnsZeroedBlock()
        {
            var a = Call("malloc", false, 32);
            _memory.FillBytes32(a, 32, 0xFF);
            Call("free", false, a);

            var b = Call("calloc", false, 4, 8);
            b.Should().Be(a);
            _memory.GetBytes32(b, 32).ToArray().Should().OnlyContain(x => x == 0);
        }

        [Fact]
        public void Strstr_ComparesRawBytes()
        {
            var haystack = CString("café?x");
            Call("strstr", false, haystack, CString("?")).Should().Be(haystack + 4, "0xE9 is not '?'");
            Call("strstr", false, haystack, CString("é")).Should().Be(haystack + 3);
            Call("strstr", false, haystack, CString("zz")).Should().Be(0u);
            Call("strstr", false, haystack, CString("")).Should().Be(haystack);
        }
    }
}
