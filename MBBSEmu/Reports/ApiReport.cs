using MBBSEmu.Disassembler.Artifacts;
using MBBSEmu.Logging;
using MBBSEmu.Module;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MBBSEmu.Reports
{
    /// <summary>
    ///     Class used to generate API Report JSON files used for logging which imported
    ///     libraries (MAJORBBS, GALGSBL, etc.) a module uses
    /// </summary>
    public class ApiReport
    {
        private readonly IMessageLogger _logger;

        internal class ApiReportRecord
        {
            public string UniqueIdentifier { get; set; }
            public string File { get; set; }
            public Dictionary<string, List<int>> Imports { get; set; }
        }

        private readonly MbbsModule _module;
        private ApiReportRecord _record;

        public ApiReport(IMessageLogger logger, MbbsModule module)
        {
            _module = module;
            _logger = logger;
        }

        public void GenerateReport()
        {
            _record = new ApiReportRecord
            {
                UniqueIdentifier = _module.ModuleIdentifier,
                File = _module.MainModuleDll.FileName,
                Imports = new Dictionary<string, List<int>>()
            };

            if (_module.Is32Bit && _module.MainModuleDll.PeFile != null)
            {
                foreach (var mod in _module.MainModuleDll.PeFile.Imports)
                {
                    if (!_record.Imports.TryGetValue(mod.DllName, out var list))
                    {
                        list = new List<int>();
                        _record.Imports[mod.DllName] = list;
                    }
                    foreach (var imp in mod.Entries)
                    {
                        if (imp.IsByOrdinal && !list.Contains(imp.Ordinal))
                            list.Add(imp.Ordinal);
                    }
                }
            }
            else
            {
                //Create Imports Records
                foreach (var nt in _module.MainModuleDll.File.ImportedNameTable.Values)
                {
                    _record.Imports.Add(nt.Name, new List<int>());
                }

                //Loop through each segment
                foreach (var s in _module.MainModuleDll.File.SegmentTable.Where(seg => seg.RelocationRecords != null && seg.RelocationRecords.Count > 0))
                {
                    foreach (var r in s.RelocationRecords.Values.Where(relo => relo.Flag == EnumRecordsFlag.ImportName || relo.Flag == EnumRecordsFlag.ImportOrdinal))
                    {
                        var key = _module.MainModuleDll.File.ImportedNameTable[r.TargetTypeValueTuple.Item2].Name;
                        var ordinal = r.TargetTypeValueTuple.Item3;
                        if (!_record.Imports[key].Contains(ordinal))
                            _record.Imports[key].Add(ordinal);
                    }
                }
            }

            File.WriteAllText($"{_module.ModulePath}{_module.ModuleIdentifier}_api.json", System.Text.Json.JsonSerializer.Serialize(_record));
            _logger.Info($"Generated API Report: {_module.ModuleIdentifier}_api.json");
        }
    }
}
