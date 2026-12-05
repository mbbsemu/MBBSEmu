using FluentAssertions;
using MBBSEmu.Disassembler;
using MBBSEmu.HostProcess.Structs;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using MBBSEmu.Resources;
using System;
using System.Linq;
using Xunit;

namespace MBBSEmu.Tests.Memory
{
    /// <summary>
    ///     Pointers the host reads out of 32-bit memory and structs are flat, so arithmetic on them carries past 64KB
    /// </summary>
    public class Flat32Pointers_Tests : TestBase
    {
        private readonly Flat32MemoryCore _memory = new(new MessageLogger());

        [Fact]
        public void GetPointer_ReturnsFlatPointer_ThroughTheInterface()
        {
            _memory.EnsureRange(0x20000000, 0x10000);
            _memory.SetDWord32(0x20000100, 0x1000FFF8);

            IMemoryCore core = _memory;
            var p = core.GetPointer(FarPtr.FromUInt32(0x20000100));
            p.IsFlat.Should().BeTrue();
            (p + 0x10).ToUInt32().Should().Be(0x10010008u);
            core.GetPointer(0x2000, 0x0100).IsFlat.Should().BeTrue();
        }

        [Fact]
        public void Struct32_PointerFields_AreFlat()
        {
            var user = new User32();
            BitConverter.GetBytes(0x1000FFF8u).CopyTo(user.Data, 0x44); // cltptr offset in MAJORBBS.H
            (user.Clsptr + 0x10).ToUInt32().Should().Be(0x10010008u);

            var fsd = new FsdscbStruct(new byte[FsdscbStruct.GetSize(true)], true);
            fsd.fldvfy = FarPtr.FromUInt32(0x1000FFF8);
            (fsd.fldvfy + 0x10).ToUInt32().Should().Be(0x10010008u);

            var fsd16 = new FsdscbStruct(new byte[FsdscbStruct.GetSize(false)], false);
            fsd16.fldvfy = new FarPtr(0x1000, 0xFFF8);
            (fsd16.fldvfy + 0x10).Should().Be(new FarPtr(0x1000, 0x0008), "16-bit pointers still wrap within the segment");
        }

        [Fact]
        public void AllocateLargeVariable_HoldsMoreThan64KB()
        {
            const uint size = 96u * 1001u; // USER32 for 1000 channels
            var p = _memory.AllocateLargeVariable("BIG", size, declarePointer: true);

            _memory.GetVariablePointer("BIG").ToUInt32().Should().Be(p.ToUInt32());
            ((IMemoryCore)_memory).GetPointer("*BIG").ToUInt32().Should().Be(p.ToUInt32());
            _memory.GetBytes32(p.ToUInt32(), (int)size).ToArray().Should().OnlyContain(b => b == 0);

            var next = _memory.Malloc(16).ToUInt32();
            (next >= p.ToUInt32() + size || next + 16 <= p.ToUInt32()).Should().BeTrue("later allocations don't overlap it");
        }

        [Fact]
        public void PEFile_RvaInZeroFilledSectionTail_HasNoFileOffset()
        {
            var bytes = ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL");
            var pe = new PEFile(new MessageLogger(), "MBBSEMU32.DLL", bytes);
            var sec = pe.Sections.FirstOrDefault(s => s.VirtualSize > s.SizeOfRawData);
            if (sec == null)
                return; // no bss-style section in this image

            pe.RvaToFileOffset(sec.VirtualAddress).Should().Be((int)sec.PointerToRawData);
            pe.RvaToFileOffset(sec.VirtualAddress + sec.SizeOfRawData).Should().Be(-1);
        }

        [Fact]
        public void CrossPageWrite_IntoUnmappedPage_WritesNothing()
        {
            _memory.EnsureRange(0x20010000, 0x10000); // 0x2002 page stays unmapped
            _memory.SetWord32(0x2001FFFC, 0x1111);
            _memory.SetWord32(0x2001FFFE, 0x2222);

            Action dword = () => _memory.SetDWord32(0x2001FFFE, 0xAABBCCDD);
            Action qword = () => _memory.SetQWord32(0x2001FFFC, 0x1122334455667788);
            Action word = () => _memory.SetWord32(0x2001FFFF, 0xEEFF);

            dword.Should().Throw<AccessViolationException>();
            qword.Should().Throw<AccessViolationException>();
            word.Should().Throw<AccessViolationException>();
            _memory.GetWord32(0x2001FFFC).Should().Be(0x1111);
            _memory.GetWord32(0x2001FFFE).Should().Be(0x2222);
        }

        [Fact]
        public void PEFile_DependencyDllNames_IncludeForwarderTargets()
        {
            var bytes = ResourceManager.GetTestResourceManager().GetResource("MBBSEmu.Tests.Assets.MBBSEMU32.DLL");
            var pe = new PEFile(new MessageLogger(), "MBBSEMU32.DLL", bytes);
            pe.Exports.Add(new PEExport { Name = "helper", Forwarder = "HELPER.realHelper" });
            pe.Exports.Add(new PEExport { Name = "again", Forwarder = "helper.#3" });

            var deps = pe.DependencyDllNames.ToList();
            deps.Should().Contain(d => d.Equals("KERNEL32.dll", StringComparison.OrdinalIgnoreCase));
            deps.Count(d => d.Equals("HELPER.dll", StringComparison.OrdinalIgnoreCase)).Should().Be(1);
        }
}
}
