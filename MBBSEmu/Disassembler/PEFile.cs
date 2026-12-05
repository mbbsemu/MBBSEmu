using MBBSEmu.Logging;
using MBBSEmu.Util;
using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MBBSEmu.Disassembler
{
    public class PESection
    {
        public string Name { get; init; }
        public uint VirtualSize { get; init; }
        public uint VirtualAddress { get; init; }
        public uint SizeOfRawData { get; init; }
        public uint PointerToRawData { get; init; }
        public uint Characteristics { get; init; }
        public byte[] RawData { get; init; }
    }

    public class PEExport
    {
        public ushort Ordinal { get; init; }
        public string Name { get; init; }
        public uint Rva { get; init; }
        public string Forwarder { get; init; }
    }

    public class PEImportEntry
    {
        public uint IatRva { get; init; }
        public bool IsByOrdinal { get; init; }
        public ushort Ordinal { get; init; }
        public string Name { get; init; }
    }

    public class PEImportModule
    {
        public string DllName { get; init; }
        public List<PEImportEntry> Entries { get; init; } = new();
    }

    public readonly struct PEBaseRelocation
    {
        public uint Rva { get; init; }
        public byte Type { get; init; }
    }

    public readonly struct PEDataDirectory
    {
        public uint VirtualAddress { get; init; }
        public uint Size { get; init; }
    }

    /// <summary>
    ///     Parses a 32-bit Windows PE32 (i386) DLL/EXE file.
    /// </summary>
    public class PEFile
    {
        public const ushort IMAGE_FILE_MACHINE_I386 = 0x014C;
        public const ushort IMAGE_NT_OPTIONAL_HDR32_MAGIC = 0x010B;
        public const byte IMAGE_REL_BASED_ABSOLUTE = 0;
        public const byte IMAGE_REL_BASED_HIGH = 1;
        public const byte IMAGE_REL_BASED_LOW = 2;
        public const byte IMAGE_REL_BASED_HIGHLOW = 3;
        public const byte IMAGE_REL_BASED_HIGHADJ = 4;

        public string Path { get; set; }
        public string FileName { get; set; }
        public readonly byte[] FileContent;
        public string CRC32 { get; set; }

        public ushort Machine { get; private set; }
        public ushort Characteristics { get; private set; }
        public uint AddressOfEntryPoint { get; private set; }
        public uint ImageBase { get; private set; }
        public uint SectionAlignment { get; private set; }
        public uint FileAlignment { get; private set; }
        public uint SizeOfImage { get; private set; }
        public uint SizeOfHeaders { get; private set; }
        public uint LoadedImageBase { get; set; }

        public PEDataDirectory[] DataDirectories { get; private set; }
        public List<PESection> Sections { get; private set; } = new();
        public List<PEExport> Exports { get; private set; } = new();

        /// <summary>
        ///     DLL names this image depends on: its imports, plus the DLLs its export forwarders ("C.symbol") point at
        /// </summary>
        public IEnumerable<string> DependencyDllNames => Imports.Select(i => i.DllName)
            .Concat(Exports.Where(e => !string.IsNullOrEmpty(e.Forwarder) && e.Forwarder.LastIndexOf('.') > 0)
                .Select(e => e.Forwarder[..e.Forwarder.LastIndexOf('.')] + ".dll"))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        public List<PEImportModule> Imports { get; private set; } = new();
        public List<PEBaseRelocation> BaseRelocations { get; private set; } = new();

        private readonly IMessageLogger _logger;

        public PEFile(IMessageLogger logger, string fullFilePath, ReadOnlySpan<byte> data)
        {
            _logger = logger;
            FileContent = data.ToArray();
            CRC32 = BitConverter.ToString(new Crc32().ComputeHash(FileContent)).Replace("-", string.Empty);
            var f = new FileInfo(fullFilePath);
            Path = f.DirectoryName + System.IO.Path.DirectorySeparatorChar;
            FileName = f.Name;
            Load();
        }

        /// <summary>
        ///     Returns true if the byte buffer begins with a valid MZ header pointing to a PE32 ("PE\0\0" + 0x010B) header.
        /// </summary>
        public static bool IsPE32(ReadOnlySpan<byte> data)
        {
            if (data.Length < 0x40)
                return false;

            // Check 'MZ'
            if (data[0] != (byte)'M' || data[1] != (byte)'Z')
                return false;

            var peOffset = BitConverter.ToInt32(data.Slice(0x3C, 4));
            if (peOffset < 0 || peOffset > data.Length - 26)
                return false;

            // Check 'PE\0\0'
            if (data[peOffset] != (byte)'P' || data[peOffset + 1] != (byte)'E' ||
                data[peOffset + 2] != 0 || data[peOffset + 3] != 0)
                return false;

            var magic = BitConverter.ToUInt16(data.Slice(peOffset + 24, 2));
            return magic == IMAGE_NT_OPTIONAL_HDR32_MAGIC;
        }

        private void Load()
        {
            var data = FileContent;
            if (data.Length < 0x40 || data[0] != (byte)'M' || data[1] != (byte)'Z')
                throw new Exception("Invalid DOS MZ header");

            var peOffset = BitConverter.ToInt32(data, 0x3C);
            if (peOffset < 0 || peOffset > data.Length - 24)
                throw new Exception("Invalid PE header offset");

            if (data[peOffset] != (byte)'P' || data[peOffset + 1] != (byte)'E' ||
                data[peOffset + 2] != 0 || data[peOffset + 3] != 0)
                throw new Exception("Invalid PE signature");

            // COFF File Header (20 bytes starting at peOffset + 4)
            var coffOff = peOffset + 4;
            Machine = BitConverter.ToUInt16(data, coffOff);
            if (Machine != IMAGE_FILE_MACHINE_I386)
                throw new NotSupportedException($"Unsupported PE machine type: 0x{Machine:X4} (only i386 0x014C is supported)");

            var numberOfSections = BitConverter.ToUInt16(data, coffOff + 2);
            var sizeOfOptionalHeader = BitConverter.ToUInt16(data, coffOff + 16);
            Characteristics = BitConverter.ToUInt16(data, coffOff + 18);

            // Optional Header (PE32)
            var optOff = coffOff + 20;
            if (sizeOfOptionalHeader < 96 || optOff > data.Length - sizeOfOptionalHeader)
                throw new Exception("Invalid PE optional header");

            var magic = BitConverter.ToUInt16(data, optOff);
            if (magic != IMAGE_NT_OPTIONAL_HDR32_MAGIC)
                throw new NotSupportedException($"Unsupported PE optional header magic: 0x{magic:X4} (only PE32 0x010B is supported)");

            AddressOfEntryPoint = BitConverter.ToUInt32(data, optOff + 16);
            ImageBase = BitConverter.ToUInt32(data, optOff + 28);
            LoadedImageBase = ImageBase;
            SectionAlignment = BitConverter.ToUInt32(data, optOff + 32);
            FileAlignment = BitConverter.ToUInt32(data, optOff + 36);
            SizeOfImage = BitConverter.ToUInt32(data, optOff + 56);
            SizeOfHeaders = BitConverter.ToUInt32(data, optOff + 60);

            var numberOfRvaAndSizes = BitConverter.ToUInt32(data, optOff + 92);
            var maxDirs = Math.Min(16u, (uint)((sizeOfOptionalHeader - 96) / 8));
            var dirCount = (int)Math.Min(numberOfRvaAndSizes, maxDirs);
            DataDirectories = new PEDataDirectory[16];
            for (var i = 0; i < dirCount; i++)
            {
                var dOff = optOff + 96 + i * 8;
                DataDirectories[i] = new PEDataDirectory
                {
                    VirtualAddress = BitConverter.ToUInt32(data, dOff),
                    Size = BitConverter.ToUInt32(data, dOff + 4)
                };
            }

            // Section Headers (40 bytes each)
            var secOff = optOff + sizeOfOptionalHeader;
            if ((long)secOff + (long)numberOfSections * 40 > data.Length)
                throw new Exception("Invalid PE section table");

            Sections = new List<PESection>(numberOfSections);
            for (var i = 0; i < numberOfSections; i++)
            {
                var sOff = secOff + i * 40;
                var name = Encoding.ASCII.GetString(data, sOff, 8).TrimEnd('\0');
                var virtualSize = BitConverter.ToUInt32(data, sOff + 8);
                var virtualAddress = BitConverter.ToUInt32(data, sOff + 12);
                var sizeOfRawData = BitConverter.ToUInt32(data, sOff + 16);
                var pointerToRawData = BitConverter.ToUInt32(data, sOff + 20);
                var characteristics = BitConverter.ToUInt32(data, sOff + 36);

                var available = pointerToRawData < (uint)data.Length ? (uint)data.Length - pointerToRawData : 0u;
                var copyLen = (int)Math.Min(sizeOfRawData, available);
                var rawData = new byte[copyLen];
                if (copyLen > 0)
                    Array.Copy(data, (int)pointerToRawData, rawData, 0, copyLen);

                Sections.Add(new PESection
                {
                    Name = name,
                    VirtualSize = virtualSize,
                    VirtualAddress = virtualAddress,
                    SizeOfRawData = sizeOfRawData,
                    PointerToRawData = pointerToRawData,
                    Characteristics = characteristics,
                    RawData = rawData
                });
            }

            ParseExports();
            ParseImports();
            ParseBaseRelocations();
        }

        public int RvaToFileOffset(uint rva)
        {
            if (rva < SizeOfHeaders && rva < (uint)FileContent.Length)
                return (int)rva;

            foreach (var sec in Sections)
            {
                // Only the part of the section backed by file data maps to a file offset; the zero-filled virtual
                // tail (VirtualSize > SizeOfRawData) and raw file-alignment padding (SizeOfRawData > VirtualSize) do not
                var mappedRaw = sec.VirtualSize != 0 ? Math.Min(sec.SizeOfRawData, sec.VirtualSize) : sec.SizeOfRawData;
                if (rva >= sec.VirtualAddress && (rva - sec.VirtualAddress) < mappedRaw)
                {
                    var offset = (ulong)sec.PointerToRawData + (rva - sec.VirtualAddress);
                    if (offset < (ulong)FileContent.Length)
                        return (int)offset;
                    return -1;
                }
            }

            return -1;
        }

        private string ReadCStringAtRva(uint rva)
        {
            var off = RvaToFileOffset(rva);
            if (off < 0)
                return string.Empty;

            var end = Array.IndexOf(FileContent, (byte)0, off);
            if (end < 0)
                end = FileContent.Length;

            return Encoding.ASCII.GetString(FileContent, off, end - off);
        }

        private void ParseExports()
        {
            var dir = DataDirectories[0];
            if (dir.VirtualAddress == 0 || dir.Size == 0)
                return;

            var off = RvaToFileOffset(dir.VirtualAddress);
            if (off < 0 || off + 40 > FileContent.Length)
                return;

            var ordinalBase = BitConverter.ToUInt32(FileContent, off + 16);
            var numberOfFunctions = BitConverter.ToUInt32(FileContent, off + 20);
            var numberOfNames = BitConverter.ToUInt32(FileContent, off + 24);
            var addressOfFunctionsRva = BitConverter.ToUInt32(FileContent, off + 28);
            var addressOfNamesRva = BitConverter.ToUInt32(FileContent, off + 32);
            var addressOfNameOrdinalsRva = BitConverter.ToUInt32(FileContent, off + 36);

            if (addressOfFunctionsRva == 0)
                return;

            var funcOff = RvaToFileOffset(addressOfFunctionsRva);
            var namesOff = addressOfNamesRva != 0 ? RvaToFileOffset(addressOfNamesRva) : -1;
            var ordsOff = addressOfNameOrdinalsRva != 0 ? RvaToFileOffset(addressOfNameOrdinalsRva) : -1;

            if (funcOff < 0)
                return;

            // A malformed header can claim more entries than the file holds: only read what's there
            var functionCount = Math.Min(numberOfFunctions, (uint)Math.Max(0, (FileContent.Length - funcOff) / 4));
            if (functionCount < numberOfFunctions)
                _logger?.Warn($"PE32 export table claims {numberOfFunctions} functions but the file holds {functionCount}");

            var namesByIndex = new Dictionary<int, List<string>>();
            if (namesOff >= 0 && ordsOff >= 0)
            {
                var nameCount = Math.Min(numberOfNames, (uint)Math.Max(0, Math.Min((FileContent.Length - namesOff) / 4, (FileContent.Length - ordsOff) / 2)));
                if (nameCount < numberOfNames)
                    _logger?.Warn($"PE32 export table claims {numberOfNames} names but the file holds {nameCount}");

                for (var i = 0; i < nameCount; i++)
                {
                    var nameRva = BitConverter.ToUInt32(FileContent, namesOff + i * 4);
                    var ordIndex = BitConverter.ToUInt16(FileContent, ordsOff + i * 2);
                    var name = ReadCStringAtRva(nameRva);
                    if (!namesByIndex.TryGetValue(ordIndex, out var list))
                        namesByIndex[ordIndex] = list = new List<string>(1);
                    if (!list.Contains(name))
                        list.Add(name);
                }
            }

            for (var i = 0; i < functionCount; i++)
            {
                var funcRva = BitConverter.ToUInt32(FileContent, funcOff + i * 4);
                if (funcRva == 0)
                    continue;

                // An RVA falling inside the export directory points to a "DLL.Symbol" forwarder string, not code
                var isForwarder = funcRva >= dir.VirtualAddress && (funcRva - dir.VirtualAddress) < dir.Size;
                var forwarder = isForwarder ? ReadCStringAtRva(funcRva) : null;
                var rva = isForwarder ? 0u : funcRva;
                var ordinal = (ushort)(ordinalBase + (uint)i);

                if (namesByIndex.TryGetValue(i, out var names) && names.Count > 0)
                {
                    foreach (var name in names)
                    {
                        Exports.Add(new PEExport
                        {
                            Ordinal = ordinal,
                            Name = name,
                            Rva = rva,
                            Forwarder = forwarder
                        });
                    }
                }
                else
                {
                    Exports.Add(new PEExport
                    {
                        Ordinal = ordinal,
                        Name = null,
                        Rva = rva,
                        Forwarder = forwarder
                    });
                }
            }
        }

        private void ParseImports()
        {
            var dir = DataDirectories[1];
            if (dir.VirtualAddress == 0 || dir.Size == 0)
                return;

            var off = RvaToFileOffset(dir.VirtualAddress);
            if (off < 0)
                return;

            while (off + 20 <= FileContent.Length)
            {
                var originalFirstThunk = BitConverter.ToUInt32(FileContent, off);
                var nameRva = BitConverter.ToUInt32(FileContent, off + 12);
                var firstThunk = BitConverter.ToUInt32(FileContent, off + 16);

                if (originalFirstThunk == 0 && nameRva == 0 && firstThunk == 0)
                    break;

                if (firstThunk == 0)
                {
                    off += 20;
                    continue;
                }

                var dllName = nameRva != 0 ? ReadCStringAtRva(nameRva) : string.Empty;
                var module = new PEImportModule { DllName = dllName };

                var lookupRva = originalFirstThunk != 0 ? originalFirstThunk : firstThunk;
                var lookupOff = RvaToFileOffset(lookupRva);
                if (lookupOff >= 0)
                {
                    var idx = 0u;
                    while (lookupOff + (long)idx * 4 + 4 <= FileContent.Length)
                    {
                        var thunkData = BitConverter.ToUInt32(FileContent, lookupOff + (int)(idx * 4));
                        if (thunkData == 0)
                            break;

                        var iatRvaLong = (ulong)firstThunk + (ulong)idx * 4;
                        if (iatRvaLong + 4 > SizeOfImage)
                            break;
                        var iatRva = (uint)iatRvaLong;
                        if ((thunkData & 0x80000000u) != 0)
                        {
                            module.Entries.Add(new PEImportEntry
                            {
                                IatRva = iatRva,
                                IsByOrdinal = true,
                                Ordinal = (ushort)(thunkData & 0xFFFF)
                            });
                        }
                        else
                        {
                            var funcName = thunkData <= uint.MaxValue - 2 ? ReadCStringAtRva(thunkData + 2) : string.Empty;
                            module.Entries.Add(new PEImportEntry
                            {
                                IatRva = iatRva,
                                IsByOrdinal = false,
                                Name = funcName
                            });
                        }

                        idx++;
                    }
                }

                Imports.Add(module);
                off += 20;
            }
        }

        private void ParseBaseRelocations()
        {
            var dir = DataDirectories[5];
            if (dir.VirtualAddress == 0 || dir.Size == 0)
                return;

            var off = RvaToFileOffset(dir.VirtualAddress);
            if (off < 0)
                return;

            var end = (int)Math.Min((long)off + dir.Size, FileContent.Length);
            while (off <= end - 8)
            {
                var pageRva = BitConverter.ToUInt32(FileContent, off);
                var blockSize = BitConverter.ToUInt32(FileContent, off + 4);
                if (blockSize < 8 || blockSize > (uint)(end - off))
                    break;

                var count = (int)((blockSize - 8) / 2);
                for (var i = 0; i < count; i++)
                {
                    var entryOff = off + 8 + i * 2;
                    if (entryOff + 2 > end)
                        break;

                    var entry = BitConverter.ToUInt16(FileContent, entryOff);
                    var type = (byte)(entry >> 12);
                    var offset = (uint)(entry & 0x0FFF);

                    if (type == IMAGE_REL_BASED_ABSOLUTE)
                        continue;

                    var rvaLong = (ulong)pageRva + offset;
                    if (rvaLong > uint.MaxValue)
                        throw new InvalidDataException($"PE32 base relocation RVA overflow (page 0x{pageRva:X8} + 0x{offset:X3})");

                    BaseRelocations.Add(new PEBaseRelocation
                    {
                        Rva = (uint)rvaLong,
                        Type = type
                    });
                }

                off += (int)blockSize;
            }
        }
    }
}
