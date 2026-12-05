using MBBSEmu.Disassembler;
using MBBSEmu.IO;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using MBBSEmu.Util;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MBBSEmu.Module
{
    public class MbbsDll
    {
        private readonly IMessageLogger _logger;

        private readonly IFileUtility _fileUtility;

        /// <summary>
        ///     16-bit NE Module DLL
        /// </summary>
        public NEFile File;

        /// <summary>
        ///     32-bit PE32 Module DLL (non-null when the loaded DLL is a Win32 PE32 binary)
        /// </summary>
        public PEFile PeFile;

        /// <summary>
        ///     True when this DLL is a 32-bit Windows PE32 binary
        /// </summary>
        public bool Is32Bit => PeFile != null;

        public string FileName => PeFile?.FileName ?? File?.FileName;
        public string CRC32 => PeFile?.CRC32 ?? File?.CRC32;
        public int FileLength => PeFile?.FileContent?.Length ?? File?.FileContent?.Length ?? 0;

        /// <summary>
        ///     Entry Points for the Module, as defined by register_module()
        /// </summary>
        public Dictionary<string, FarPtr> EntryPoints { get; set; }

        /// <summary>
        ///     The Segment Offset in the Memory Core that the DLL will be loaded in
        ///
        ///     Segment 1 of the DLL will become SegmentOffset, Segment 2 will be SegmentOffset + 1, etc.
        ///
        ///     This value will be used during relocation patching so CALL FAR calls will be within the same Memory Space
        /// </summary>
        public ushort SegmentOffset { get; set; }

        /// <summary>
        ///     State returned by REGISTER_MODULE
        ///
        ///     Used to identify module within The MajorBBS/Worldgroup
        ///
        ///     Because sub-DLL's also have an _INIT_ routine and can call REGISTER_MODULE, this is associated at the DLL level
        /// </summary>
        public short StateCode { get; set; }

        public MbbsDll(IFileUtility fileUtility, IMessageLogger logger)
        {
            _fileUtility = fileUtility;
            _logger = logger;

            EntryPoints = new Dictionary<string, FarPtr>();
        }

        public bool Load(string file, string path, IEnumerable<ModulePatch> modulePatches)
        {
            var neFile = _fileUtility.FindFile(path, $"{file}.DLL");
            var fullNeFilePath = Path.Combine(path, neFile);
            if (!System.IO.File.Exists(fullNeFilePath))
            {
                _logger.Warn($"Unable to Load {neFile}");
                return false;
            }

            var fileData = System.IO.File.ReadAllBytes(fullNeFilePath);
            var fileCRC32 = BitConverter.ToString(new Crc32().ComputeHash(fileData)).Replace("-", string.Empty);

            //Absolute Offset Patching
            //We perform Absolute Patching here as this is the last stop before the data is loaded into the NE file and split into Segments
            if (modulePatches != null)
            {
                foreach (var p in modulePatches.Where(x => (bool)x?.Enabled && x.AbsoluteOffset > 0))
                {
                    if (string.Compare(p.CRC32, fileCRC32, StringComparison.InvariantCultureIgnoreCase) != 0)
                    {
                        _logger.Error($"Unable to apply patch {p.Name}: Module CRC32 Mismatch (Expected: {p.CRC32}, Actual: {fileCRC32})");
                        continue;
                    }

                    _logger.Info($"Applying Patch: {p.Name} to Absolute Offet {p.AbsoluteOffset}");
                    var bytesToPatch = p.GetBytes();
                    Array.Copy(bytesToPatch.ToArray(), 0, fileData, p.AbsoluteOffset,
                        bytesToPatch.Length);
                }
            }

            if (PEFile.IsPE32(fileData))
            {
                PeFile = new PEFile(_logger, fullNeFilePath, fileData);

                //Segment:offset patches have no meaning for a flat PE32 image; absolute file-offset patches (above) still apply
                if (modulePatches != null)
                {
                    foreach (var p in modulePatches.Where(x => (bool)x?.Enabled && x.Addresses?.Count > 0 &&
                                 string.Compare(x.CRC32, fileCRC32, StringComparison.InvariantCultureIgnoreCase) == 0))
                        _logger.Warn($"Patch {p.Name} not applied: segment:offset address patches aren't supported for 32-bit PE32 module {file}; use an absolute offset patch");
                }

                return true;
            }

            File = new NEFile(_logger, fullNeFilePath, fileData);

            //Address Patching
            if (modulePatches != null)
            {
                foreach (var p in modulePatches.Where(x => (bool)x?.Enabled && x.Addresses?.Count > 0))
                {
                    if (string.Compare(p.CRC32, fileCRC32, StringComparison.InvariantCultureIgnoreCase) != 0)
                    {
                        _logger.Error($"Unable to apply patch {p.Name}: Module CRC32 Mismatch (Expected: {p.CRC32}, Actual: {fileCRC32})");
                        continue;
                    }

                    foreach (var a in p.Addresses)
                    {
                        var bytesToPatch = p.GetBytes();
                        _logger.Info($"Applying Patch: {p.Name} to {a}");
                        Array.Copy(bytesToPatch.ToArray(), 0, File.SegmentTable.First(x => x.Ordinal == a.Segment).Data,
                            a.Offset,
                            bytesToPatch.Length);
                    }
                }
            }

            return true;
        }
    }
}