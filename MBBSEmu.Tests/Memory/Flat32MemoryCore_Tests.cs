using FluentAssertions;
using MBBSEmu.Disassembler;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using MBBSEmu.Resources;
using System;
using System.Linq;
using Xunit;

namespace MBBSEmu.Tests.Memory
{
    public class Flat32MemoryCore_Tests : TestBase
    {
        private readonly IMessageLogger _logger = new MessageLogger();

        [Fact]
        public void PEFile_IdentifiesAndParses32BitDll()
        {
            var rm = ResourceManager.GetTestResourceManager();
            var peBytes = rm.GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL");
            var neBytes = rm.GetResource("MBBSEmu.Tests.Assets.MBBSEMU.DLL");

            PEFile.IsPE32(peBytes).Should().BeTrue();
            PEFile.IsPE32(neBytes).Should().BeFalse();

            var pe = new PEFile(_logger, "MBBSEMU32.DLL", peBytes);
            pe.Machine.Should().Be(PEFile.IMAGE_FILE_MACHINE_I386);
            pe.ImageBase.Should().Be(0x10000000u);
            pe.AddressOfEntryPoint.Should().NotBe(0u);
            pe.Sections.Should().Contain(s => s.Name == ".text");
            pe.Exports.Should().Contain(e => e.Name == "_init__mbbsemu");
            pe.Imports.Should().Contain(m => m.DllName.Equals("WGSERVER.EXE", StringComparison.OrdinalIgnoreCase));
            pe.Imports.Should().Contain(m => m.DllName.Equals("GALGSBL.DLL", StringComparison.OrdinalIgnoreCase));
            pe.Imports.Should().Contain(m => m.DllName.Equals("KERNEL32.dll", StringComparison.OrdinalIgnoreCase));
            pe.BaseRelocations.Should().NotBeEmpty();
        }

        [Fact]
        public void Flat32MemoryCore_MapsImageAndRelocatesOnCollision()
        {
            var rm = ResourceManager.GetTestResourceManager();
            var peBytes = rm.GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL");

            var memory = new Flat32MemoryCore(_logger);

            var pe1 = new PEFile(_logger, "MBBSEMU32.DLL", peBytes);
            var base1 = memory.MapPEImage(pe1);
            base1.Should().Be(pe1.ImageBase);
            // MZ signature intact at LoadedImageBase (MSVC CRT checks it)
            memory.GetWord32(base1).Should().Be(0x5A4D);

            // Second copy must relocate to a non-overlapping base and apply HIGHLOW relocations
            var pe2 = new PEFile(_logger, "MBBSEMU32_COPY.DLL", peBytes);
            var base2 = memory.MapPEImage(pe2);
            base2.Should().NotBe(base1);
            memory.GetWord32(base2).Should().Be(0x5A4D);

            var highLowReloc = pe1.BaseRelocations.First(r => r.Type == PEFile.IMAGE_REL_BASED_HIGHLOW);
            var val1 = memory.GetDWord32(base1 + highLowReloc.Rva);
            var val2 = memory.GetDWord32(base2 + highLowReloc.Rva);
            unchecked(val2 - val1).Should().Be(unchecked(base2 - base1));
        }

        [Fact]
        public void Flat32MemoryCore_TebAndCrossPageAccess()
        {
            var memory = new Flat32MemoryCore(_logger);

            // TEB self-pointer at FS:[0x18] and StackBase at FS:[0x04]
            memory.GetDWord32(Flat32MemoryCore.TEB_BASE + 0x18).Should().Be(Flat32MemoryCore.TEB_BASE);
            memory.GetDWord32(Flat32MemoryCore.TEB_BASE + 0x04).Should().Be(Flat32MemoryCore.STACK_TOP);
            memory.GetDWord32(Flat32MemoryCore.TEB_BASE + 0x08).Should().Be(Flat32MemoryCore.STACK_LIMIT);

            // Cross-page DWord / QWord / array read & write across 0x2001FFFF -> 0x20020000
            memory.EnsurePage(0x2001);
            memory.EnsurePage(0x2002);
            const uint boundary = 0x2001FFFE;
            memory.SetDWord32(boundary, 0x11223344u);
            memory.GetDWord32(boundary).Should().Be(0x11223344u);
            memory.GetByte32(0x2001FFFE).Should().Be(0x44);
            memory.GetByte32(0x2001FFFF).Should().Be(0x33);
            memory.GetByte32(0x20020000).Should().Be(0x22);
            memory.GetByte32(0x20020001).Should().Be(0x11);

            // Null page access throws AccessViolationException
            Action nullRead = () => memory.GetByte32(0);
            nullRead.Should().Throw<AccessViolationException>();
        }

        [Fact]
        public void Flat32MemoryCore_HeapAndThunkAllocation()
        {
            var memory = new Flat32MemoryCore(_logger);

            var p1 = memory.Malloc(100);
            var p2 = memory.Malloc(200);
            p1.ToUInt32().Should().BeGreaterThanOrEqualTo(Flat32MemoryCore.HEAP_BASE);
            p2.ToUInt32().Should().BeGreaterThan(p1.ToUInt32());
            // Small allocations stay within a single 64KB page
            ((p1.ToUInt32() + 99) >> 16).Should().Be(p1.ToUInt32() >> 16);

            var t1 = memory.AllocateThunk();
            var t2 = memory.AllocateThunk();
            t1.Should().BeGreaterThanOrEqualTo(Flat32MemoryCore.THUNK_BASE);
            t2.Should().Be(t1 + 4);
        }
    }
}
