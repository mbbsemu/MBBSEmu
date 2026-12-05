using FluentAssertions;
using MBBSEmu.HostProcess.Structs;
using MBBSEmu.Memory;
using System;
using System.IO;
using System.Text;
using Xunit;

namespace MBBSEmu.Tests.Structs
{
    /// <summary>
    ///     Verifies every 32-bit host structure's byte offsets and sizes against the official
    ///     MajorBBS v10 SDK headers compiled with MSVC x86 /Zp8 (StructMemberAlignment = 8Bytes,
    ///     WIN32;GCWINNT;GCMVC;BBSVER=1000, GCV2 undefined), as well as 16-bit layout preservation.
    /// </summary>
    public class Struct32Layout_Tests
    {
        [Fact]
        public void User32_MatchesMajorBbsV10SdkLayout()
        {
            // MAJORBBS.H (#ifndef GCV2): sizeof(struct user) == 88 (0x58)
            User32.Size.Should().Be(88);

            var u = new User32
            {
                Flags = 0x11223344u,
                Tckrst = 0x22334455u,
                Tckonl = 0x33445566u,
                Baud = 115200u,
                UserClass = 6,
                Keys = FarPtr.FromUInt32(0x20001234u),
                State = 10,
                Substt = 2,
                Lofstt = 3,
                Usetmr = 4,
                Minut4 = 5,
                Countr = 7,
                Pfnacc = 8,
                Nazapc = 9,
                Linlim = 11,
                Lingo = 1,
                Entstt = 12,
                Clsptr = FarPtr.FromUInt32(0x20005678u),
                Polrou = FarPtr.FromUInt32(0x1000ABCDu),
                Crdrat = 13,
                Tspxt = 14,
                Col = 15,
                Wid = 80,
                Ech = (byte)'*',
                Byecnt = 16,
                Lcstat = 17,
            };

            BitConverter.ToUInt32(u.Data, 0x00).Should().Be(0x11223344u);
            BitConverter.ToUInt32(u.Data, 0x04).Should().Be(0x22334455u);
            BitConverter.ToUInt32(u.Data, 0x08).Should().Be(0x33445566u);
            BitConverter.ToUInt32(u.Data, 0x0C).Should().Be(115200u);
            BitConverter.ToInt32(u.Data, 0x10).Should().Be(6);
            BitConverter.ToUInt32(u.Data, 0x14).Should().Be(0x20001234u);
            BitConverter.ToInt32(u.Data, 0x18).Should().Be(10);
            BitConverter.ToInt32(u.Data, 0x1C).Should().Be(2);
            BitConverter.ToInt32(u.Data, 0x20).Should().Be(3);
            BitConverter.ToInt32(u.Data, 0x24).Should().Be(4);
            BitConverter.ToInt32(u.Data, 0x28).Should().Be(5);
            BitConverter.ToInt32(u.Data, 0x2C).Should().Be(7);
            BitConverter.ToInt32(u.Data, 0x30).Should().Be(8);
            BitConverter.ToInt32(u.Data, 0x34).Should().Be(9);
            BitConverter.ToInt32(u.Data, 0x38).Should().Be(11);
            BitConverter.ToInt32(u.Data, 0x3C).Should().Be(1);
            BitConverter.ToInt32(u.Data, 0x40).Should().Be(12);
            BitConverter.ToUInt32(u.Data, 0x44).Should().Be(0x20005678u);
            BitConverter.ToUInt32(u.Data, 0x48).Should().Be(0x1000ABCDu);
            BitConverter.ToInt16(u.Data, 0x4C).Should().Be(13);
            BitConverter.ToUInt16(u.Data, 0x4E).Should().Be(14);
            u.Data[0x50].Should().Be(15);
            u.Data[0x51].Should().Be(80);
            u.Data[0x52].Should().Be((byte)'*');
            u.Data[0x53].Should().Be(16);
            u.Data[0x54].Should().Be(17);
        }

        [Fact]
        public void User32_BaudAbove16Bits_SurvivesARoundTripThroughTheSession()
        {
            var user32 = new User32 { Baud = 115200 };
            var user = new User();

            user32.CopyTo(user);
            user.Baud.Should().Be(ushort.MaxValue, "the 16-bit record saturates");
            user32.CopyFrom(user);
            user32.Baud.Should().Be(115200u);

            user.Baud = 2400; // the session changed it
            user32.CopyFrom(user);
            user32.Baud.Should().Be(2400u);
        }

        [Fact]
        public void BtvFile32_MatchesDfaApiV10SdkLayout()
        {
            // DFAAPI.H (#elif defined(GCWINNT)): sizeof(struct dfablk) == 340 (0x154)
            BtvFileStruct.Size32.Should().Be(340);

            var bb = new BtvFileStruct(true)
            {
                filenam = FarPtr.FromUInt32(0x20001000u),
                reclen = 256,
                key = FarPtr.FromUInt32(0x20002000u),
                data = FarPtr.FromUInt32(0x20003000u),
                lastkn = 3,
            };
            bb.SetKeyLength(0, 10);
            bb.SetKeyLength(23, 77);

            BitConverter.ToUInt32(bb.Data, 0x80).Should().Be(0x20001000u);
            BitConverter.ToUInt16(bb.Data, 0x84).Should().Be(256);
            BitConverter.ToUInt32(bb.Data, 0x88).Should().Be(0x20002000u);
            BitConverter.ToUInt32(bb.Data, 0x8C).Should().Be(0x20003000u);
            BitConverter.ToInt16(bb.Data, 0x90).Should().Be(3);       // SHORT lastkn at +0x90 (144)
            BitConverter.ToUInt16(bb.Data, 0x92).Should().Be(10);     // USHORT keylns[0] at +0x92 (146)
            BitConverter.ToUInt16(bb.Data, 0x92 + 23 * 2).Should().Be(77);
            BitConverter.ToUInt16(bb.Data, 0x124).Should().Be(10);    // USHORT unpackKeySiz[0] at +0x124 (292)
            BitConverter.ToUInt16(bb.Data, 0x124 + 23 * 2).Should().Be(77);
        }

        [Fact]
        public void BtvFile16_LayoutUnchanged()
        {
            BtvFileStruct.Size.Should().Be(192);
            var bb = new BtvFileStruct(false);
            bb.lastkn = 3;
            bb.SetKeyLength(0, 10);
            BitConverter.ToUInt16(bb.Data, 142).Should().Be(3);
            BitConverter.ToUInt16(bb.Data, 144).Should().Be(10);
        }

        [Fact]
        public void UserAccount_MatchesUStructsV10SdkLayout()
        {
            // UStructs.h (#ifndef GCV2): sizeof(struct usracc) == 304 (0x130)
            UserAccount.Size.Should().Be(338);
            UserAccount.Size32.Should().Be(304);

            var ua = new UserAccount("Sysop")
            {
                timtdy = 123456,
                daystt = 42,
                fgvdys = 7,
                creds = 5000,
            };

            BitConverter.ToInt32(ua.Data, 272).Should().Be(123456);
            BitConverter.ToUInt16(ua.Data, 276).Should().Be(42);
            BitConverter.ToUInt16(ua.Data, 278).Should().Be(7);
            BitConverter.ToInt32(ua.Data, 280).Should().Be(5000);

            var data32 = ua.GetData(is32Bit: true);
            data32.Length.Should().Be(304);
            BitConverter.ToUInt16(data32, 276).Should().Be(42);
            BitConverter.ToInt32(data32, 280).Should().Be(5000);
        }

        [Fact]
        public void ModuleStruct32_MatchesMajorBbsV10SdkLayout()
        {
            // MAJORBBS.H: sizeof(struct module) == 64 (0x40)
            ModuleStruct.Size.Should().Be(61);
            ModuleStruct.Size32.Should().Be(64);

            var raw = new byte[ModuleStruct.Size32];
            Encoding.ASCII.GetBytes("TestMod\0").CopyTo(raw, 0);
            BitConverter.GetBytes(0x10001000u).CopyTo(raw, 28); // lonrou
            BitConverter.GetBytes(0x10002000u).CopyTo(raw, 32); // sttrou
            BitConverter.GetBytes(0x10009000u).CopyTo(raw, 60); // finrou

            var mod = ModuleStruct.From32Bit(raw);
            mod.lonrou.ToUInt32().Should().Be(0x10001000u);
            mod.sttrou.ToUInt32().Should().Be(0x10002000u);
            mod.finrou.ToUInt32().Should().Be(0x10009000u);
            mod.To32BitData().Should().Equal(raw);
        }

        [Fact]
        public void FsdStructs32_MatchFsdHeaderV10SdkLayout()
        {
            // FSD.H: sizeof(struct fsdscb) == 192 (0xC0), sizeof(struct fsdfld) == 36 (0x24)
            FsdscbStruct.Size.Should().Be(166);
            FsdscbStruct.Size32.Should().Be(192);

            var scb = new FsdscbStruct(new byte[FsdscbStruct.Size32], is32Bit: true)
            {
                fldspc = FarPtr.FromUInt32(0x20000100u),
                fldvfy = FarPtr.FromUInt32(0x10002200u),
                crsatr = 0x07,
                numfld = 5,
                numtpl = 4,
                hlpoff = 120,
                allans = 200,
                state = 2,
                ftmptr = FarPtr.FromUInt32(0x20000300u),
                flags = 0x11,
                altptr = FarPtr.FromUInt32(0x20000400u),
                xitkey = 0x0D,
                chgcnt = 3,
                maxy = 24,
            };
            BitConverter.ToUInt32(scb.Data, 0x00).Should().Be(0x20000100u);
            BitConverter.ToUInt32(scb.Data, 0x10).Should().Be(0x10002200u);
            scb.Data[0x14].Should().Be(0x07);
            BitConverter.ToInt32(scb.Data, 0x18).Should().Be(5);
            BitConverter.ToInt32(scb.Data, 0x1C).Should().Be(4);
            BitConverter.ToInt32(scb.Data, 0x34).Should().Be(120);
            BitConverter.ToInt32(scb.Data, 0x38).Should().Be(200);
            scb.Data[0x3C].Should().Be(2);
            BitConverter.ToUInt32(scb.Data, 0xAC).Should().Be(0x20000300u);
            scb.Data[0xB0].Should().Be(0x11);
            BitConverter.ToUInt32(scb.Data, 0xB4).Should().Be(0x20000400u);
            BitConverter.ToInt32(scb.Data, 0xB8).Should().Be(0x0D);
            scb.Data[0xBC].Should().Be(3);
            scb.Data[0xBD].Should().Be(24);

            FsdfldStruct.Size.Should().Be(23);
            FsdfldStruct.Size32.Should().Be(36);
            var fld = new FsdfldStruct(is32Bit: true)
            {
                flags = 0x80,
                fspoff = 10,
                tmpoff = 20,
                mbpoff = 30,
                ansoff = 40,
                anslen = 5,
            };
            fld.Data[12].Should().Be(0x80);
            BitConverter.ToInt32(fld.Data, 16).Should().Be(10);
            BitConverter.ToInt32(fld.Data, 20).Should().Be(20);
            BitConverter.ToInt32(fld.Data, 24).Should().Be(30);
            BitConverter.ToInt32(fld.Data, 28).Should().Be(40);
            fld.Data[32].Should().Be(5);
        }

        [Fact]
        public void RemainingHostStructs32_MatchV10SdkLayouts()
        {
            // FTG.H: sizeof(struct ftg) == 24 (0x18), tshndl at +20
            FtgStruct.Size.Should().Be(22);
            FtgStruct.Size32.Should().Be(24);
            var ftg = new FtgStruct(is32Bit: true)
            {
                flags = 3,
                tshndl = FarPtr.FromUInt32(0x10004444u),
            };
            ftg.Data[17].Should().Be(3);
            BitConverter.ToUInt32(ftg.Data, 20).Should().Be(0x10004444u);

            // FTF.H: sizeof(struct ftfscb) == 88 (0x58)
            FtfscbStruct.Size.Should().Be(77);
            FtfscbStruct.Size32.Should().Be(88);

            // GCSPSRV.H: sizeof(struct agent) == 28 (0x1C), pointers at +12/+16/+20/+24
            AgentStruct.Size.Should().Be(25);
            AgentStruct.Size32.Should().Be(28);
            var agentRaw = new byte[AgentStruct.Size32];
            Encoding.ASCII.GetBytes("APP1\0").CopyTo(agentRaw, 0);
            BitConverter.GetBytes(0x10001111u).CopyTo(agentRaw, 12);
            BitConverter.GetBytes(0x10002222u).CopyTo(agentRaw, 16);
            BitConverter.GetBytes(0x10003333u).CopyTo(agentRaw, 20);
            BitConverter.GetBytes(0x10004444u).CopyTo(agentRaw, 24);
            var agent = new AgentStruct(agentRaw, is32Bit: true);
            agent.read.ToUInt32().Should().Be(0x10001111u);
            agent.write.ToUInt32().Should().Be(0x10002222u);
            agent.xferdone.ToUInt32().Should().Be(0x10003333u);
            agent.abort.ToUInt32().Should().Be(0x10004444u);

            // MAJORBBS.H (!GCV2): sizeof(struct sysvbl) == 464 (0x1D0), calls at +12, lonmsg at +44
            SysvblStruct.Size.Should().Be(1300);
            SysvblStruct.Size32.Should().Be(464);
            var sv = new SysvblStruct(is32Bit: true) { calls = new[] { 10, 20, 30, 40, 50, 60, 70, 80 } };
            BitConverter.ToInt32(sv.Data, 12).Should().Be(10);
            BitConverter.ToInt32(sv.Data, 40).Should().Be(80);

            // LINGO.H: sizeof(struct lingo) == 149 (0x95)
            LingoStruct.Size.Should().Be(146);
            LingoStruct.Size32.Should().Be(149);

            // USRACC.H (!GCV2): sizeof(struct uidxrf) == 46 (0x2E)
            UidxrefStruct.Size.Should().Be(52);
            UidxrefStruct.Size32.Should().Be(46);

            // MAJORBBS.H: sizeof(struct textvar) == 20 (0x14), varrou at +16
            TextvarStruct.Size.Should().Be(20);
            var tvar = new TextvarStruct("MYVAR", FarPtr.FromUInt32(0x10008888u));
            var tvarRoundTrip = new TextvarStruct(tvar.Data);
            tvarRoundTrip.varrou.ToUInt32().Should().Be(0x10008888u);

            // FIOAPI.H: sizeof(struct ffblk) == 276 (0x114)
            FndblkStruct.StructSize.Should().Be(43);
            FndblkStruct.StructSize32.Should().Be(276);
            var ff = new FndblkStruct(is32Bit: true)
            {
                SearchHandle = 99,
                Size = 4096,
                DateTime = new DateTime(2025, 2, 22, 10, 30, 0),
                Name = "LONGFILENAME_EXAMPLE.TXT",
            };
            ff.SetAttributes(FileAttributes.Archive | FileAttributes.ReadOnly);
            BitConverter.ToInt32(ff.Data, 0).Should().Be(99);
            BitConverter.ToInt32(ff.Data, 4).Should().Be(4096);
            BitConverter.ToUInt32(ff.Data, 8).Should().Be((uint)(FndblkStruct.AttributeFlags.Archive | FndblkStruct.AttributeFlags.ReadOnly));
            Encoding.ASCII.GetString(ff.Data, 16, 24).Should().Be("LONGFILENAME_EXAMPLE.TXT");
            ff.Name.Should().Be("LONGFILENAME_EXAMPLE.TXT");
        }
    }
}
