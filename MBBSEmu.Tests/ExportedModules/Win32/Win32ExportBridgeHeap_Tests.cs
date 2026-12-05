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

        [Fact]
        public void Realloc_ToZero_FreesAndReturnsNull()
        {
            var a = Call("malloc", false, 48);
            Call("realloc", false, a, 0).Should().Be(0u);
            Call("malloc", false, 48).Should().Be(a, "the block was freed");
        }

        [Fact]
        public void HeapReAlloc_ToZero_ReleasesOldBlock()
        {
            var heap = Call("GetProcessHeap", true);
            var a = Call("HeapAlloc", true, heap, 0, 48);
            var b = Call("HeapReAlloc", true, heap, 0, a, 0);
            b.Should().NotBe(0u, "HeapReAlloc to zero bytes returns a zero-size block");
            Call("HeapAlloc", true, heap, 0, 48).Should().Be(a, "the old block was released");
        }

        [Fact]
        public void UnimplementedCrtImport_ThrowsAtCall()
        {
            Action act = () => Call("_CxxThrowException", false, 0, 0);
            act.Should().Throw<NotImplementedException>().WithMessage("*_CxxThrowException*");
        }

        [Fact]
        public void Memmove_Overlapping_And_Memset()
        {
            var buf = Call("malloc", false, 16);
            _memory.SetBytes32(buf, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
            Call("memmove", false, buf + 2, buf, 6).Should().Be(buf + 2);
            _memory.GetBytes32(buf, 8).ToArray().Should().Equal(1, 2, 1, 2, 3, 4, 5, 6);

            Call("memset", false, buf, 0x41, 3);
            _memory.GetBytes32(buf, 4).ToArray().Should().Equal(0x41, 0x41, 0x41, 2);
        }

        [Fact]
        public void Memcpy_CountPastAddressSpace_IsAnAccessViolation()
        {
            var buf = Call("malloc", false, 16);
            Action act = () => Call("memcpy", false, buf, buf + 8, 0xFFFFFFF0);
            act.Should().Throw<AccessViolationException>();
        }

        private string ReadString(uint ptr, int max) =>
            Encoding.Latin1.GetString(_memory.GetBytes32(ptr, max).ToArray());

        [Fact]
        public void Snprintf_Standard_TruncatesWithTerminatorAndReturnsFullLength()
        {
            var buf = Call("malloc", false, 16);
            _memory.FillBytes32(buf, 16, 0xAA);
            Call("snprintf", false, buf, 4, CString("abcdef")).Should().Be(6u);
            ReadString(buf, 5).Should().Be("abc\0\u00AA");
        }

        [Fact]
        public void Underscore_Snprintf_Legacy_NoTerminatorAndMinusOneOnTruncation()
        {
            var buf = Call("malloc", false, 16);
            _memory.FillBytes32(buf, 16, 0xAA);
            Call("_snprintf", false, buf, 4, CString("abcdef")).Should().Be(0xFFFFFFFFu);
            ReadString(buf, 5).Should().Be("abcd\u00AA");

            _memory.FillBytes32(buf, 16, 0xAA);
            Call("_snprintf", false, buf, 4, CString("abcd")).Should().Be(4u, "an exact fit returns count without a terminator");
            ReadString(buf, 5).Should().Be("abcd\u00AA");

            Call("_snprintf", false, buf, 8, CString("ab")).Should().Be(2u);
            ReadString(buf, 3).Should().Be("ab\0");
        }

        [Theory]
        [InlineData(2UL, 6u)]           // STANDARD_SNPRINTF_BEHAVIOR (vsnprintf)
        [InlineData(1UL, 0xFFFFFFFFu)]  // LEGACY_VSPRINTF_NULL_TERMINATION (_vsnprintf)
        public void StdioCommonVsprintf_HonoursOptions(ulong options, uint expected)
        {
            var buf = Call("malloc", false, 16);
            var fmt = CString("abcdef");
            Call("__stdio_common_vsprintf", false, (uint)options, (uint)(options >> 32), buf, 4, fmt, 0, 0).Should().Be(expected);
        }

        [Fact]
        public void StdioCommonVsprintfS_TruncationIsAnError()
        {
            var buf = Call("malloc", false, 16);
            _memory.FillBytes32(buf, 16, 0xAA);
            Call("__stdio_common_vsprintf_s", false, 0, 0, buf, 4, CString("abcdef"), 0, 0).Should().Be(0xFFFFFFFFu);
            _memory.GetByte32(buf).Should().Be(0);

            Call("__stdio_common_vsprintf_s", false, 0, 0, buf, 8, CString("abc"), 0, 0).Should().Be(3u);
            ReadString(buf, 4).Should().Be("abc\0");
        }

        [Fact]
        public void UnresolvedSystemDllImport_ThrowsAtCall()
        {
            var thunk = _bridge.ResolveImport("USER32.dll", new PEImportEntry { Name = "MessageBoxA" }, null);
            _cpu.Reset32(Flat32MemoryCore.STACK_TOP);
            Action act = () => _bridge.InvokeThunk(thunk, _cpu);
            act.Should().Throw<NotImplementedException>().WithMessage("*USER32.dll!MessageBoxA*");
        }

        [Fact]
        public void GetModuleHandleA_UnknownName_FailsWithModNotFound()
        {
            Call("GetModuleHandleA", true, CString("NOSUCH.DLL")).Should().Be(0u);
            Call("GetLastError", true).Should().Be(126u);
        }

        private uint ScanBuffer(int size) => _memory.Malloc((uint)size).ToUInt32();

        [Fact]
        public void Sscanf_FloatConversions()
        {
            var i = ScanBuffer(4);
            var d = ScanBuffer(8);
            var f = ScanBuffer(4);
            var e = ScanBuffer(8);
            Call("sscanf", false, CString("12 3.5 -0.25 1.5e3"), CString("%d %lf %f %le"), i, d, f, e).Should().Be(4u);
            _memory.GetDWord32(i).Should().Be(12u);
            BitConverter.UInt64BitsToDouble(_memory.GetQWord32(d)).Should().Be(3.5);
            BitConverter.UInt32BitsToSingle(_memory.GetDWord32(f)).Should().Be(-0.25f);
            BitConverter.UInt64BitsToDouble(_memory.GetQWord32(e)).Should().Be(1500.0);
        }

        [Fact]
        public void Sscanf_ExponentWithoutDigits_IsNotConsumed()
        {
            var d = ScanBuffer(8);
            var rest = ScanBuffer(8);
            Call("sscanf", false, CString("2ex"), CString("%lf%s"), d, rest).Should().Be(2u);
            BitConverter.UInt64BitsToDouble(_memory.GetQWord32(d)).Should().Be(2.0);
            Encoding.ASCII.GetString(_memory.GetString32(rest, stripNull: true)).Should().Be("ex");
        }

        [Fact]
        public void Sscanf_Scansets()
        {
            var name = ScanBuffer(16);
            var n = ScanBuffer(4);
            var word = ScanBuffer(16);
            Call("sscanf", false, CString("bob smith,42 xyz"), CString("%[^,],%d %[a-z]"), name, n, word).Should().Be(3u);
            Encoding.ASCII.GetString(_memory.GetString32(name, stripNull: true)).Should().Be("bob smith");
            _memory.GetDWord32(n).Should().Be(42u);
            Encoding.ASCII.GetString(_memory.GetString32(word, stripNull: true)).Should().Be("xyz");

            var bracket = ScanBuffer(16);
            Call("sscanf", false, CString("]]a"), CString("%[]]"), bracket).Should().Be(1u);
            Encoding.ASCII.GetString(_memory.GetString32(bracket, stripNull: true)).Should().Be("]]");
        }

        [Fact]
        public void Sscanf_I64_WritesEightBytes()
        {
            var v = ScanBuffer(8);
            Call("sscanf", false, CString("-5"), CString("%I64d"), v).Should().Be(1u);
            _memory.GetQWord32(v).Should().Be(unchecked((ulong)-5L));
        }

        [Fact]
        public void CountedSprintf_CountZeroWithBuffer_IsNotASizeQuery()
        {
            var buf = Call("malloc", false, 16);
            _memory.FillBytes32(buf, 16, 0xAA);
            var fmt = CString("abc");

            Call("_snprintf", false, buf, 0, fmt).Should().Be(0xFFFFFFFFu, "legacy: nothing fits");
            Call("snprintf", false, buf, 0, fmt).Should().Be(3u, "C99: full length");
            Call("__stdio_common_vsprintf_s", false, 0, 0, buf, 0, fmt, 0, 0).Should().Be(0xFFFFFFFFu);
            _memory.GetByte32(buf).Should().Be(0xAA, "count 0 writes nothing");

            Call("_snprintf", false, 0, 0, fmt).Should().Be(3u, "a NULL buffer is a size query");
        }

        [Fact]
        public void PurecallAndTerminateProcess_AreCrashes_NotNormalReturns()
        {
            Action purecall = () => Call("_purecall", false);
            purecall.Should().Throw<InvalidOperationException>().WithMessage("*Pure virtual*");

            Action terminate = () => Call("TerminateProcess", true, 0xFFFFFFFF, 3);
            terminate.Should().Throw<InvalidOperationException>().WithMessage("*exit code 3*");
        }

        [Fact]
        public void Sscanf_CLocaleWhitespace_And_HighBitLiterals()
        {
            // 0x85 (CP437 à) and 0xA0 (CP437 á) must NOT be treated as whitespace; format byte 0xA0 must match literally
            var word = ScanBuffer(16);
            var n = ScanBuffer(4);
            var inputBytes = new byte[] { 0x85, (byte)'a', 0xA0, (byte)'7', 0 };
            var fmtBytes = new byte[] { (byte)'%', (byte)'2', (byte)'s', 0xA0, (byte)'%', (byte)'d', 0 };
            var inputPtr = _memory.Malloc((uint)inputBytes.Length).ToUInt32();
            var fmtPtr = _memory.Malloc((uint)fmtBytes.Length).ToUInt32();
            _memory.SetBytes32(inputPtr, inputBytes);
            _memory.SetBytes32(fmtPtr, fmtBytes);

            Call("sscanf", false, inputPtr, fmtPtr, word, n).Should().Be(2u);
            _memory.GetBytes32(word, 3).ToArray().Should().Equal(0x85, (byte)'a', 0);
            _memory.GetDWord32(n).Should().Be(7u);
        }

        [Fact]
        public void Sscanf_PercentPercent_SkipsLeadingWhitespace_And_HexFloat()
        {
            var n = ScanBuffer(4);
            Call("sscanf", false, CString("  %42"), CString("%%%d"), n).Should().Be(1u);
            _memory.GetDWord32(n).Should().Be(42u);

            var d = ScanBuffer(8);
            Call("sscanf", false, CString("0x1.8p+1"), CString("%la"), d).Should().Be(1u);
            BitConverter.UInt64BitsToDouble(_memory.GetQWord32(d)).Should().Be(3.0);
        }

        [Fact]
        public void VsprintfS_NullBuffer_ReturnsError()
        {
            var fmt = CString("abc");
            Call("__stdio_common_vsprintf_s", false, 0, 0, 0, 10, fmt, 0, 0).Should().Be(0xFFFFFFFFu);
        }

        [Fact]
        public void Tls_ValidAndInvalidSlots_UpdateLastError()
        {
            var idx = Call("TlsAlloc", true);
            Call("SetLastError", true, 5);
            Call("TlsGetValue", true, idx).Should().Be(0u);
            Call("GetLastError", true).Should().Be(0u, "TlsGetValue clears LastError on a valid slot");

            Call("TlsSetValue", true, idx, 0xCAFEBABEu).Should().Be(1u);
            Call("TlsGetValue", true, idx).Should().Be(0xCAFEBABEu);
            Call("TlsFree", true, idx).Should().Be(1u);

            // Freed/unallocated slot must fail with ERROR_INVALID_PARAMETER (87)
            Call("TlsSetValue", true, idx, 1).Should().Be(0u);
            Call("GetLastError", true).Should().Be(87u);
            Call("TlsFree", true, idx).Should().Be(0u);
            Call("GetLastError", true).Should().Be(87u);
        }

        [Fact]
        public void ThreadId_MatchesTeb_And_ProcessorFeaturesOmitMmx()
        {
            var tid = Call("GetCurrentThreadId", true);
            tid.Should().Be(_memory.GetDWord32(Flat32MemoryCore.TEB_BASE + 0x24));

            Call("IsProcessorFeaturePresent", true, 3).Should().Be(0u, "MMX is not implemented");
            Call("IsProcessorFeaturePresent", true, 2).Should().Be(1u, "CMPXCHG8B is implemented");
        }

        [Fact]
        public void SscanfS_SecureMode_ConsumesBufferSizeAndEnforcesBounds()
        {
            var word = ScanBuffer(16);
            var ch = ScanBuffer(4);
            var scan = ScanBuffer(16);
            var num = ScanBuffer(4);

            // Via __stdio_common_vsscanf with _CRT_INTERNAL_SCANF_SECURECRT (options = 1)
            var vaList = _memory.Malloc(28).ToUInt32();
            _memory.SetDWord32(vaList + 0, word);
            _memory.SetDWord32(vaList + 4, 16);
            _memory.SetDWord32(vaList + 8, ch);
            _memory.SetDWord32(vaList + 12, 1);
            _memory.SetDWord32(vaList + 16, scan);
            _memory.SetDWord32(vaList + 20, 16);
            _memory.SetDWord32(vaList + 24, num);

            Call("__stdio_common_vsscanf", false, 1, 0, CString("hello Xabc 99"), 0xFFFFFFFFu, CString("%s %c%[a-z] %d"), 0, vaList)
                .Should().Be(4u);
            Encoding.ASCII.GetString(_memory.GetString32(word, stripNull: true)).Should().Be("hello");
            _memory.GetByte32(ch).Should().Be((byte)'X');
            Encoding.ASCII.GetString(_memory.GetString32(scan, stripNull: true)).Should().Be("abc");
            _memory.GetDWord32(num).Should().Be(99u);

            // Buffer too small (needs 6 bytes for "hello" + NUL, given 4): zeroes buffer and stops
            _memory.FillBytes32(word, 16, 0xAA);
            Call("sscanf_s", false, CString("hello 123"), CString("%s %d"), word, 4u, num).Should().Be(0u);
            _memory.GetByte32(word).Should().Be(0);
        }

        [Fact]
        public void Sscanf_UppercaseF_And_LiteralInputExhaustion()
        {
            var d = ScanBuffer(8);
            Call("sscanf", false, CString("2.5"), CString("%lF"), d).Should().Be(1u);
            BitConverter.UInt64BitsToDouble(_memory.GetQWord32(d)).Should().Be(2.5);

            var x = ScanBuffer(4);
            Call("sscanf", false, CString(""), CString("x=%d"), x).Should().Be(0xFFFFFFFFu);
            Call("sscanf", false, CString("a"), CString("ab%d"), x).Should().Be(0xFFFFFFFFu);
            Call("sscanf", false, CString("ax"), CString("ab%d"), x).Should().Be(0u, "matching failure returns 0, not EOF");
        }

        [Fact]
        public void Sscanf_HexFloat_ExtremeExponentsAndLongMantissa()
        {
            var d = ScanBuffer(8);
            Call("sscanf", false, CString("0x1p999999999999"), CString("%lf"), d).Should().Be(1u);
            BitConverter.UInt64BitsToDouble(_memory.GetQWord32(d)).Should().Be(double.PositiveInfinity);

            Call("sscanf", false, CString("0x1p-999999999999"), CString("%lf"), d).Should().Be(1u);
            BitConverter.UInt64BitsToDouble(_memory.GetQWord32(d)).Should().Be(0.0);

            var longOne = "0x1." + new string('0', 300) + "p0";
            Call("sscanf", false, CString(longOne), CString("%lf"), d).Should().Be(1u);
            BitConverter.UInt64BitsToDouble(_memory.GetQWord32(d)).Should().Be(1.0);

            var longSmall = "0x0." + new string('0', 256) + "1p1024";
            Call("sscanf", false, CString(longSmall), CString("%lf"), d).Should().Be(1u);
            BitConverter.UInt64BitsToDouble(_memory.GetQWord32(d)).Should().Be(0.0625);
        }

        [Theory]
        [InlineData("0x", "%x", 0u)]
        [InlineData("0xg", "%x", 0u)]
        [InlineData("0x1F", "%x", 0x1Fu)]
        [InlineData("0x", "%i", 0u)]
        [InlineData("0x1F", "%i", 0x1Fu)]
        public void Sscanf_HexPrefix_OnlyWhenADigitFollows(string input, string format, uint expected)
        {
            var v = ScanBuffer(4);
            _memory.SetDWord32(v, 0xDEADBEEF);
            Call("sscanf", false, CString(input), CString(format), v).Should().Be(1u);
            _memory.GetDWord32(v).Should().Be(expected);
        }

        [Fact]
        public void Realloc_OfPointerThatIsntAHeapBlock_CopiesNothing()
        {
            var block = Call("malloc", false, 64);
            _memory.FillBytes32(block, 64, 0x5A);
            var interior = block + 8; // not the start of a live block

            var result = Call("realloc", false, interior, 4096);
            result.Should().NotBe(0u);
            _memory.GetBytes32(result, 4096).ToArray().Should().OnlyContain(b => b == 0);
            Call("malloc", false, 64).Should().NotBe(block, "the original block wasn't freed");
        }

        [Fact]
        public void HeapReAlloc_InPlaceOnly_ResizesWithinTheBlockOrFails()
        {
            const uint HEAP_REALLOC_IN_PLACE_ONLY = 0x10;
            var heap = Call("GetProcessHeap", true);
            var p = Call("HeapAlloc", true, heap, 0, 100); // size class 112
            _memory.SetDWord32(p, 0x12345678);

            Call("HeapReAlloc", true, heap, HEAP_REALLOC_IN_PLACE_ONLY, p, 110).Should().Be(p);
            _memory.GetDWord32(p).Should().Be(0x12345678u, "the block didn't move");

            Call("HeapReAlloc", true, heap, HEAP_REALLOC_IN_PLACE_ONLY, p, 5000).Should().Be(0u);
            Call("GetLastError", true).Should().Be(8u);
            _memory.GetDWord32(p).Should().Be(0x12345678u, "a failed in-place resize leaves the block alone");
        }

        [Theory]
        [InlineData("  42", 42u)]
        [InlineData("\t-7x", 0xFFFFFFF9u)]
        [InlineData("\u001F42", 0u)]   // not C whitespace
        public void Atoi_UsesCLocaleWhitespaceAndDigits(string text, uint expected)
        {
            Call("atoi", false, CString(text)).Should().Be(expected);
        }

        [Fact]
        public void OnexitTables_RunLastRegisteredFirst_AndOnlyOnce()
        {
            var ran = new System.Collections.Generic.List<uint>();
            _bridge.ExecuteRoutine = ran.Add;
            const uint table = 0x20001000;

            Call("_register_onexit_function", false, table, 0x10001111);
            Call("_register_onexit_function", false, table, 0x10002222);
            Call("_register_onexit_function", false, 0x20002000, 0x10009999); // another table
            Call("_execute_onexit_table", false, table).Should().Be(0u);
            ran.Should().Equal(0x10002222u, 0x10001111u);

            Call("_execute_onexit_table", false, table);
            ran.Should().HaveCount(2, "a table runs once");

            Call("_crt_atexit", false, 0x1000AAAA);
            Call("_crt_atexit", false, 0x1000BBBB);
            _bridge.RunProcessExitHandlers();
            ran.Should().Equal(0x10002222u, 0x10001111u, 0x1000BBBBu, 0x1000AAAAu);
        }

        [Fact]
        public void TimeFunctions_UseTheInjectedClock()
        {
            var clock = new MBBSEmu.Date.FakeClock { Now = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc), CurrentTick = 12.345 };
            var bridge = new Win32ExportBridge(null, _memory, null, null, new MessageLogger(), clock);
            uint CallK(string name, params uint[] args)
            {
                var thunk = bridge.ResolveKernel32Import(new PEImportEntry { Name = name });
                _cpu.Reset32(Flat32MemoryCore.STACK_TOP);
                for (var i = args.Length - 1; i >= 0; i--) _cpu.PushDWord(args[i]);
                _cpu.PushDWord(0xDEADBEEF);
                bridge.InvokeThunk(thunk, _cpu);
                return _cpu.Registers.EAX;
            }

            CallK("GetTickCount").Should().Be(12345u);

            var ft = _memory.Malloc(8).ToUInt32();
            CallK("GetSystemTimeAsFileTime", ft);
            _memory.GetQWord32(ft).Should().Be((ulong)clock.Now.ToFileTimeUtc());

            var counter = _memory.Malloc(8).ToUInt32();
            var freq = _memory.Malloc(8).ToUInt32();
            CallK("QueryPerformanceFrequency", freq);
            CallK("QueryPerformanceCounter", counter);
            ((double)_memory.GetQWord32(counter) / _memory.GetQWord32(freq)).Should().BeApproximately(12.345, 1e-6);
        }

        [Fact]
        public void PeerDllForwarder_ResolvesToTheTarget()
        {
            var bytes = MBBSEmu.Resources.ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            MBBSEmu.Module.MbbsDll Dll(string name, uint loadBase)
            {
                var pe = new PEFile(new MessageLogger(), name, bytes) { FileName = name, LoadedImageBase = loadBase };
                pe.Exports.Clear();
                return new MBBSEmu.Module.MbbsDll(null, new MessageLogger()) { PeFile = pe };
            }

            var b = Dll("B.DLL", 0x10100000);
            var c = Dll("C.DLL", 0x10200000);
            b.PeFile.Exports.Add(new PEExport { Name = "helper", Forwarder = "C.realHelper" });
            b.PeFile.Exports.Add(new PEExport { Name = "byOrd", Forwarder = "C.#7" });
            b.PeFile.Exports.Add(new PEExport { Name = "loop", Forwarder = "B.loop" });
            c.PeFile.Exports.Add(new PEExport { Name = "realHelper", Rva = 0x1234 });
            c.PeFile.Exports.Add(new PEExport { Name = "seven", Ordinal = 7, Rva = 0x7777 });
            var dlls = new[] { b, c };

            _bridge.ResolveImport("B.DLL", new PEImportEntry { Name = "helper" }, dlls).Should().Be(0x10201234u);
            _bridge.ResolveImport("B.DLL", new PEImportEntry { Name = "byOrd" }, dlls).Should().Be(0x10207777u);

            // A forwarding cycle ends at the depth limit as an unresolved (throwing) import
            var loopThunk = _bridge.ResolveImport("B.DLL", new PEImportEntry { Name = "loop" }, dlls);
            loopThunk.Should().BeGreaterThanOrEqualTo(Flat32MemoryCore.THUNK_BASE);
        }

        [Fact]
        public void InitializeOnexitTable_LeavesTheEmptyEncodedNullState()
        {
            var table = _memory.Malloc(12).ToUInt32();
            _memory.FillBytes32(table, 12, 0xFF);
            Call("_initialize_onexit_table", false, table).Should().Be(0u);
            _memory.GetBytes32(table, 12).ToArray().Should().OnlyContain(b => b == 0,
                "first == -1 would make vcruntime's _onexit use the process-wide table instead of the DLL's");
        }

        [Fact]
        public void GetTickCount_WithTheRealClock_CountsFromSystemBoot()
        {
            var before = unchecked((uint)Environment.TickCount64);
            var bridge = new Win32ExportBridge(null, _memory, null, null, new MessageLogger());
            var thunk = bridge.ResolveKernel32Import(new PEImportEntry { Name = "GetTickCount" });
            _cpu.Reset32(Flat32MemoryCore.STACK_TOP);
            _cpu.PushDWord(0xDEADBEEF);
            bridge.InvokeThunk(thunk, _cpu);

            unchecked(_cpu.Registers.EAX - before).Should().BeLessThan(5000u, "it's the host's uptime, not time since the bridge was created");
        }

        [Fact]
        public void UnresolvedForwarder_NamesTheImportThatWasRequested()
        {
            var bytes = MBBSEmu.Resources.ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var pe = new PEFile(new MessageLogger(), "B.DLL", bytes) { FileName = "B.DLL", LoadedImageBase = 0x10100000 };
            pe.Exports.Clear();
            pe.Exports.Add(new PEExport { Name = "helper", Forwarder = "NTDLL.RtlAllocateHeap" });
            var dlls = new[] { new MBBSEmu.Module.MbbsDll(null, new MessageLogger()) { PeFile = pe } };

            var thunk = _bridge.ResolveImport("B.DLL", new PEImportEntry { Name = "helper" }, dlls);
            _cpu.Reset32(Flat32MemoryCore.STACK_TOP);
            Action call = () => _bridge.InvokeThunk(thunk, _cpu);
            call.Should().Throw<NotImplementedException>().WithMessage("*NTDLL.dll!RtlAllocateHeap*forwarded from B.DLL!helper*");
        }

        [Fact]
        public void OnexitHandler_RegisteredWhileTheTableRuns_StillRuns()
        {
            const uint table = 0x20003000;
            var ran = new System.Collections.Generic.List<uint>();
            _bridge.ExecuteRoutine = handler =>
            {
                ran.Add(handler);
                if (handler == 0x1000AAAA) // a destructor that calls atexit
                    Call("_register_onexit_function", false, table, 0x1000CCCC);
                if (handler == 0x1000DDDD)
                    Call("_crt_atexit", false, 0x1000EEEE);
            };

            Call("_register_onexit_function", false, table, 0x1000AAAA);
            Call("_register_onexit_function", false, table, 0x1000BBBB);
            Call("_execute_onexit_table", false, table);
            ran.Should().Equal(0x1000BBBBu, 0x1000AAAAu, 0x1000CCCCu);

            ran.Clear();
            Call("_crt_atexit", false, 0x1000DDDD);
            _bridge.RunProcessExitHandlers();
            ran.Should().Equal(0x1000DDDDu, 0x1000EEEEu);
        }

        [Fact]
        public void MalformedOrdinalForwarder_IsUnresolved()
        {
            var bytes = MBBSEmu.Resources.ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var b = new PEFile(new MessageLogger(), "B.DLL", bytes) { FileName = "B.DLL", LoadedImageBase = 0x10100000 };
            var c = new PEFile(new MessageLogger(), "C.DLL", bytes) { FileName = "C.DLL", LoadedImageBase = 0x10200000 };
            b.Exports.Clear();
            c.Exports.Clear();
            b.Exports.Add(new PEExport { Name = "helper", Forwarder = "C.#70000" });
            c.Exports.Add(new PEExport { Name = "#70000", Rva = 0x1234 }); // must not be matched by name
            var dlls = new[]
            {
                new MBBSEmu.Module.MbbsDll(null, new MessageLogger()) { PeFile = b },
                new MBBSEmu.Module.MbbsDll(null, new MessageLogger()) { PeFile = c }
            };

            var thunk = _bridge.ResolveImport("B.DLL", new PEImportEntry { Name = "helper" }, dlls);
            thunk.Should().BeGreaterThanOrEqualTo(Flat32MemoryCore.THUNK_BASE);
            _cpu.Reset32(Flat32MemoryCore.STACK_TOP);
            Action call = () => _bridge.InvokeThunk(thunk, _cpu);
            call.Should().Throw<NotImplementedException>().WithMessage("*B.DLL!helper*");
        }

        [Fact]
        public void PeerDllExports_MatchByNameCaseSensitively()
        {
            var bytes = MBBSEmu.Resources.ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL").ToArray();
            var pe = new PEFile(new MessageLogger(), "B.DLL", bytes) { FileName = "B.DLL", LoadedImageBase = 0x10100000 };
            pe.Exports.Clear();
            pe.Exports.Add(new PEExport { Name = "GetData", Rva = 0x1000 });
            pe.Exports.Add(new PEExport { Name = "getdata", Rva = 0x2000 });
            var dlls = new[] { new MBBSEmu.Module.MbbsDll(null, new MessageLogger()) { PeFile = pe } };

            _bridge.ResolveImport("B.DLL", new PEImportEntry { Name = "getdata" }, dlls).Should().Be(0x10102000u);
            _bridge.ResolveImport("b.dll", new PEImportEntry { Name = "GetData" }, dlls).Should().Be(0x10101000u, "DLL names still match ignoring case");
        }

        [Theory]
        [InlineData("usrnum", "USRNUM")]
        [InlineData("NTERMS", "NTERMS")]
        [InlineData("usrptr", "*USRPTR32")]
        [InlineData("bgnedt", "BGNEDT_PTR")]
        public void WgServerDataImportByName_BindsTheVariablesAddress(string importName, string variable)
        {
            var expected = _memory.AllocateVariable(variable, 4).ToUInt32();
            _bridge.ResolveImport("WGSERVER.EXE", new PEImportEntry { Name = importName }, null).Should().Be(expected);
        }

        [Fact]
        public void GetModuleHandleA_Null_IsTheHostExe_WithAValidHeader()
        {
            var handle = Call("GetModuleHandleA", true, 0);
            handle.Should().Be(Win32ExportBridge.HostExeImageBase);
            _memory.GetWord32(handle).Should().Be(0x5A4D);                        // MZ
            var peOffset = _memory.GetDWord32(handle + 0x3C);
            _memory.GetDWord32(handle + peOffset).Should().Be(0x00004550u);        // PE\0\0
            _memory.GetWord32(handle + peOffset + 0x18).Should().Be(0x010B);      // PE32 optional header
        }

        [Fact]
        public void GetModuleHandleA_HostExeByName_IsTheSameAsNull()
        {
            Call("GetModuleHandleA", true, CString("wgserver.exe")).Should().Be(Win32ExportBridge.HostExeImageBase);
            Call("GetModuleHandleA", true, CString("C:\\WGSERV\\WGSERVER")).Should().Be(Win32ExportBridge.HostExeImageBase);
        }

        [Fact]
        public void StdioCommonVsprintf_NoModeBits_TruncatesWithATerminator()
        {
            var buf = Call("malloc", false, 16);
            _memory.FillBytes32(buf, 16, 0xAA);
            Call("__stdio_common_vsprintf", false, 0, 0, buf, 4, CString("abcdef"), 0, 0).Should().Be(0xFFFFFFFFu);
            ReadString(buf, 4).Should().Be("abc\0");

            _memory.FillBytes32(buf, 16, 0xAA);
            Call("__stdio_common_vsprintf", false, 0, 0, buf, 4, CString("abcd"), 0, 0).Should().Be(0xFFFFFFFFu, "an exact fit leaves no room for the terminator");
            ReadString(buf, 4).Should().Be("abc\0");
        }
}
}
