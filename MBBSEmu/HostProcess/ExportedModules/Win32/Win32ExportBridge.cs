using MBBSEmu.CPU;
using MBBSEmu.Date;
using MBBSEmu.Disassembler;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using MBBSEmu.Module;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace MBBSEmu.HostProcess.ExportedModules.Win32
{
    /// <summary>
    ///     Resolves PE32 Import Address Tables (IAT) and dispatches 32-bit virtual import thunks
    ///     for WGSERVER.EXE, GALGSBL.DLL, KERNEL32.dll, VCRUNTIME140.dll, UCRT / MSVCRT,
    ///     and inter-DLL PE32 imports.
    /// </summary>
    public class Win32ExportBridge
    {
        private enum ReturnKind
        {
            Void,
            Int16Signed,
            UInt16,
            LongFromDxAx,
            Pointer,
        }

        private readonly struct ThunkEntry
        {
            public readonly string Name;
            public readonly Func<ICpuRegisters, int> Handler;

            public ThunkEntry(string name, Func<ICpuRegisters, int> handler)
            {
                Name = name;
                Handler = handler;
            }
        }

        private readonly struct WgFunctionSpec
        {
            public readonly ushort ExportModuleSegment; // Majorbbs.Segment or Galgsbl.Segment
            public readonly ushort Ordinal16;
            public readonly string Name;
            public readonly int[] ArgMap;
            public readonly ReturnKind ReturnKind;

            public WgFunctionSpec(ushort segment, ushort ordinal16, string name, string signature, ReturnKind returnKind)
            {
                ExportModuleSegment = segment;
                Ordinal16 = ordinal16;
                Name = name;
                ArgMap = BuildArgMap(signature);
                ReturnKind = returnKind;
            }
        }

        private readonly MbbsModule _module;
        private readonly Flat32MemoryCore _memory;
        private readonly Majorbbs _majorbbs;
        private readonly Galgsbl _galgsbl;
        private readonly IMessageLogger _logger;

        private readonly Dictionary<uint, ThunkEntry> _thunks = new();
        private readonly Dictionary<string, uint> _allocatedThunksByKey = new(StringComparer.Ordinal); // export names are case-sensitive
        private readonly Dictionary<uint, uint> _tlsValues = new();
        private uint _nextTlsIndex = 1;
        private uint _lastError;
        private uint _mainImageBase;

        // Worldgroup 32-bit WGSERVER.EXE ordinal -> Majorbbs/Galgsbl 16-bit function spec
        private static readonly Dictionary<ushort, WgFunctionSpec> WgServerFunctions = new()
        {
            { 289,  new WgFunctionSpec(Majorbbs.Segment, 87,   "bgncnc",          "",       ReturnKind.Void) },
            { 304,  new WgFunctionSpec(Majorbbs.Segment, 94,   "catastro",        "pv",     ReturnKind.Void) },
            { 344,  new WgFunctionSpec(Majorbbs.Segment, 119,  "clsmsg",          "p",      ReturnKind.Void) },
            { 352,  new WgFunctionSpec(Majorbbs.Segment, 121,  "cncall",          "",       ReturnKind.Pointer) },
            { 353,  new WgFunctionSpec(Majorbbs.Segment, 122,  "cncchr",          "",       ReturnKind.UInt16) },
            // cncint maps to CNCLON (126) on purpose: int is 32 bits in WG32, so the 32-bit cnclon result is what a 32-bit
            // module expects; the 16-bit CNCINT (125) would truncate to 16 bits
            { 355,  new WgFunctionSpec(Majorbbs.Segment, 126,  "cncint",          "",       ReturnKind.LongFromDxAx) },
            { 357,  new WgFunctionSpec(Majorbbs.Segment, 126,  "cnclon",          "",       ReturnKind.LongFromDxAx) },
            { 360,  new WgFunctionSpec(Majorbbs.Segment, 130,  "cncwrd",          "",       ReturnKind.Pointer) },
            { 419,  new WgFunctionSpec(Majorbbs.Segment, 158,  "dclvda",          "i",      ReturnKind.Void) },
            { 433,  new WgFunctionSpec(Majorbbs.Segment, 53,   "absbtv",          "",       ReturnKind.LongFromDxAx) },
            { 439,  new WgFunctionSpec(Majorbbs.Segment, 117,  "clsbtv",          "p",      ReturnKind.Void) },
            { 444,  new WgFunctionSpec(Majorbbs.Segment, 999,  "gabbtvl",         "plii",   ReturnKind.Void) },
            { 447,  new WgFunctionSpec(Majorbbs.Segment, 170,  "dinsbtv",         "p",      ReturnKind.Int16Signed) },
            { 451,  new WgFunctionSpec(Majorbbs.Segment, 455,  "opnbtv",          "pii",    ReturnKind.Pointer) },
            { 452,  new WgFunctionSpec(Majorbbs.Segment, 485,  "qrybtv",          "pii",    ReturnKind.Int16Signed) },
            { 453,  new WgFunctionSpec(Majorbbs.Segment, 484,  "qnpbtv",          "i",      ReturnKind.Int16Signed) },
            { 455,  new WgFunctionSpec(Majorbbs.Segment, 505,  "rstbtv",          "",       ReturnKind.Void) },
            { 456,  new WgFunctionSpec(Majorbbs.Segment, 534,  "setbtv",          "p",      ReturnKind.Void) },
            { 458,  new WgFunctionSpec(Majorbbs.Segment, 1101, "stpbtvl",         "pii",    ReturnKind.Int16Signed) },
            { 528,  new WgFunctionSpec(Majorbbs.Segment, 191,  "endcnc",          "",       ReturnKind.Int16Signed) },
            { 576,  new WgFunctionSpec(Majorbbs.Segment, 234,  "fsdapr",          "pip",    ReturnKind.Void) },
            { 580,  new WgFunctionSpec(Majorbbs.Segment, 238,  "fsdbkg",          "p",      ReturnKind.Void) },
            { 583,  new WgFunctionSpec(Majorbbs.Segment, 241,  "fsdego",          "pp",     ReturnKind.Void) },
            { 591,  new WgFunctionSpec(Majorbbs.Segment, 249,  "fsdnan",          "i",      ReturnKind.Pointer) },
            { 594,  new WgFunctionSpec(Majorbbs.Segment, 252,  "fsdord",          "i",      ReturnKind.Int16Signed) },
            { 602,  new WgFunctionSpec(Majorbbs.Segment, 878,  "fsdrhd",          "p",      ReturnKind.Void) },
            { 603,  new WgFunctionSpec(Majorbbs.Segment, 260,  "fsdrft",          "",       ReturnKind.Pointer) },
            { 604,  new WgFunctionSpec(Majorbbs.Segment, 261,  "fsdroom",         "ipi",    ReturnKind.Int16Signed) },
            { 702,  new WgFunctionSpec(Majorbbs.Segment, 326,  "getmsg",          "i",      ReturnKind.Pointer) },
            { 717,  new WgFunctionSpec(Majorbbs.Segment, 331,  "gmdnam",          "p",      ReturnKind.Pointer) },
            { 842,  new WgFunctionSpec(Majorbbs.Segment, 377,  "l2as",            "l",      ReturnKind.Pointer) },
            { 1005, new WgFunctionSpec(Majorbbs.Segment, 456,  "opnmsg",          "p",      ReturnKind.LongFromDxAx) },
            { 1016, new WgFunctionSpec(Majorbbs.Segment, 463,  "outprf",          "i",      ReturnKind.Void) },
            { 1047, new WgFunctionSpec(Majorbbs.Segment, 474,  "prf",             "pv",     ReturnKind.Void) },
            { 1052, new WgFunctionSpec(Majorbbs.Segment, 476,  "prfmsg",          "iv",     ReturnKind.Void) },
            { 1087, new WgFunctionSpec(Majorbbs.Segment, 492,  "register_module", "p",      ReturnKind.Int16Signed) },
            { 1114, new WgFunctionSpec(Majorbbs.Segment, 510,  "rstmbk",          "",       ReturnKind.Void) },
            { 1115, new WgFunctionSpec(Majorbbs.Segment, 511,  "rstrin",          "",       ReturnKind.Void) },
            { 1122, new WgFunctionSpec(Majorbbs.Segment, 515,  "rtihdlr",         "p",      ReturnKind.Void) },
            { 1123, new WgFunctionSpec(Majorbbs.Segment, 516,  "rtkick",          "ip",     ReturnKind.Void) },
            { 1134, new WgFunctionSpec(Majorbbs.Segment, 520,  "sameas",          "pp",     ReturnKind.Int16Signed) },
            { 1187, new WgFunctionSpec(Majorbbs.Segment, 543,  "setmbk",          "p",      ReturnKind.Void) },
            { 1195, new WgFunctionSpec(Majorbbs.Segment, 550,  "shocst",          "ppv",    ReturnKind.Void) },
            { 1249, new WgFunctionSpec(Majorbbs.Segment, 589,  "stzcpy",          "ppi",    ReturnKind.Pointer) },
            { 1355, new WgFunctionSpec(Majorbbs.Segment, 641,  "vfyadn",          "ip",     ReturnKind.Int16Signed) },
        };

        // Worldgroup 32-bit GALGSBL.DLL ordinal -> Galgsbl/Majorbbs 16-bit function spec
        private static readonly Dictionary<ushort, WgFunctionSpec> GalgsblFunctions = new()
        {
            { 39, new WgFunctionSpec(Galgsbl.Segment,  39,  "btupbc", "ii", ReturnKind.Int16Signed) },
            { 93, new WgFunctionSpec(Majorbbs.Segment, 862, "hrtval", "",   ReturnKind.LongFromDxAx) },
        };

        // Worldgroup 32-bit WGSERVER.EXE data variable ordinals -> Majorbbs variable names
        private static readonly Dictionary<ushort, string> WgServerVariables = new()
        {
            { 290,  "BGNEDT_PTR" },
            { 606,  "*FSDSCB" },
            { 808,  "INPLEN" },
            { 809,  "INPUT" },
            { 890,  "MARGC" },
            { 892,  "MARGV" },
            { 979,  "NTERMS" },
            { 1054, "PRFPTR" },
            { 1326, "USAPTR" },
            { 1333, "USRNUM" },
            { 1335, "*USRPTR32" },
            { 1351, "VDAPTR" },
        };

        /// <summary>
        ///     WGSERVER.EXE data exports by name (for import libraries that bind by name), mapped to the same host
        ///     variables as the ordinals in <see cref="WgServerVariables"/>. bgnedt is data too: a hookable function
        ///     pointer variable (ordinal 290 -> BGNEDT_PTR, which holds the bridge's bgnedt thunk), not a function export.
        /// </summary>
        // Host imports (WGSERVER.EXE / GALGSBL.DLL) match names ignoring case on purpose, unlike peer-DLL exports: these
        // tables are hand-written from the SDK, so an exact-case match could fail an import the real host resolves, and a
        // real import library can't produce a wrongly cased import anyway
        private static readonly Dictionary<string, string> WgServerVariablesByName = new(StringComparer.OrdinalIgnoreCase)
        {
            { "bgnedt", "BGNEDT_PTR" },
            { "fsdscb", "*FSDSCB" },
            { "inplen", "INPLEN" },
            { "input",  "INPUT" },
            { "margc",  "MARGC" },
            { "margv",  "MARGV" },
            { "nterms", "NTERMS" },
            { "prfptr", "PRFPTR" },
            { "usaptr", "USAPTR" },
            { "usrnum", "USRNUM" },
            { "usrptr", "*USRPTR32" },
            { "vdaptr", "VDAPTR" },
        };

        /// <summary>
        ///     Time source for the Win32 time functions: the host's injected clock (FakeClock in tests), so 32-bit modules
        ///     see the same time as the rest of the emulator
        /// </summary>
        private readonly IClock _clock;

        /// <summary>
        ///     Fixed QueryPerformanceFrequency: 100ns ticks, like FILETIME
        /// </summary>
        private const ulong PerformanceFrequency = 10_000_000;

        private readonly double _tickBaseMilliseconds;

        private double ElapsedMilliseconds => _tickBaseMilliseconds + _clock.CurrentTick * 1000.0;

        public Win32ExportBridge(MbbsModule module, Flat32MemoryCore memory, Majorbbs majorbbs, Galgsbl galgsbl, IMessageLogger logger,
            IClock clock = null)
        {
            _clock = clock ?? new SystemClock();
            // GetTickCount counts from system boot: with the real clock, start from the host's uptime (an injected test
            // clock stays deterministic from 0), so a module seeding rand() from it doesn't get near-identical seeds
            // Base = system uptime at the clock's start, so a bridge rebuilt by the nightly reload (same clock) keeps counting
            // from boot instead of adding the host's uptime on top again
            _tickBaseMilliseconds = _clock is SystemClock ? Math.Max(0, Environment.TickCount64 - _clock.CurrentTick * 1000.0) : 0;
            _module = module;
            _memory = memory;
            MapHostExeImage();
            _majorbbs = majorbbs;
            _galgsbl = galgsbl;
            _logger = logger;

            // Populate BGNEDT_PTR with the virtual thunk address for bgnedt()
            var bgnedtSpec = new WgFunctionSpec(Majorbbs.Segment, 1191, "bgnedt", "ipippi", ReturnKind.Void);
            var bgnedtThunk = GetOrCreateThunk("WGSERVER.EXE!bgnedt", regs => DispatchWgFunction(bgnedtSpec, regs));
            if (_memory.TryGetVariablePointer("BGNEDT_PTR", out var bgnedtPtrVar))
                _memory.SetDWord32(bgnedtPtrVar.ToUInt32(), bgnedtThunk);
        }

        /// <summary>
        ///     Builds a 16-bit parameter word ordinal -> 32-bit byte offset (from ESP + 4) map
        ///     from a compact signature string:
        ///       'i' = 16-bit int/short/char (1 word in 16-bit -> 4 bytes in 32-bit)
        ///       'p' = pointer (2 words in 16-bit -> 4 bytes in 32-bit)
        ///       'l' = 32-bit long (2 words in 16-bit -> 4 bytes in 32-bit)
        ///       'd' = 64-bit double (4 words in 16-bit -> 8 bytes in 32-bit)
        ///       'v' = varargs start (1 entry pointing at the next 32-bit stack slot)
        /// </summary>
        public static int[] BuildArgMap(string signature)
        {
            if (string.IsNullOrEmpty(signature))
                return Array.Empty<int>();

            var map = new List<int>(signature.Length * 2);
            var byteOffset = 0;

            foreach (var c in signature)
            {
                switch (c)
                {
                    case 'i':
                        map.Add(byteOffset);
                        byteOffset += 4;
                        break;
                    case 'p':
                    case 'l':
                        map.Add(byteOffset);
                        map.Add(byteOffset + 2);
                        byteOffset += 4;
                        break;
                    case 'd':
                        map.Add(byteOffset);
                        map.Add(byteOffset + 2);
                        map.Add(byteOffset + 4);
                        map.Add(byteOffset + 6);
                        byteOffset += 8;
                        break;
                    case 'v':
                        map.Add(byteOffset);
                        break;
                    default:
                        throw new ArgumentException($"Unknown signature character '{c}' in '{signature}'");
                }
            }

            return map.ToArray();
        }

        /// <summary>
        ///     Resolves every import in a loaded PE32 image, patching its IAT slots in memory.
        /// </summary>
        public void ResolveImports(PEFile pe, IReadOnlyList<MbbsDll> moduleDlls)
        {
            if (_mainImageBase == 0)
                _mainImageBase = pe.LoadedImageBase;

            foreach (var mod in pe.Imports)
            {
                foreach (var imp in mod.Entries)
                {
                    var iatVa = pe.LoadedImageBase + imp.IatRva;
                    var resolved = ResolveImport(mod.DllName, imp, moduleDlls);
                    _memory.SetDWord32(iatVa, resolved);
                }
            }
        }

        /// <summary>
        ///     Forwarder chains longer than this are treated as unresolved (guards against forwarding cycles)
        /// </summary>
        private const int MaxForwarderDepth = 8;

        internal uint ResolveImport(string dllName, PEImportEntry imp, IReadOnlyList<MbbsDll> moduleDlls, int forwardDepth = 0,
            string forwardedFrom = null)
        {
            var dll = dllName.ToUpperInvariant();

            if (dll == "WGSERVER.EXE")
                return ResolveWgServerImport(imp);

            if (dll == "GALGSBL.DLL")
                return ResolveGalgsblImport(imp);

            if (dll == "KERNEL32.DLL")
                return ResolveKernel32Import(imp);

            if (dll == "VCRUNTIME140.DLL" || dll == "VCRUNTIME140D.DLL")
                return ResolveVcRuntimeImport(imp);

            if (dll.StartsWith("API-MS-WIN-CRT-", StringComparison.Ordinal) ||
                dll == "UCRTBASE.DLL" || dll == "UCRTBASED.DLL" ||
                dll == "MSVCRT.DLL" || dll.StartsWith("MSVCR", StringComparison.Ordinal))
                return ResolveCrtImport(imp);

            // Check loaded peer PE32 DLLs in the same module
            if (moduleDlls != null)
            {
                foreach (var other in moduleDlls)
                {
                    if (other?.PeFile == null) continue;
                    if (!string.Equals(other.FileName, dllName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    foreach (var exp in other.PeFile.Exports)
                    {
                        var matches = imp.IsByOrdinal
                            ? exp.Ordinal == imp.Ordinal
                            : string.Equals(exp.Name, imp.Name, StringComparison.Ordinal); // case-sensitive, as the Windows loader
                        if (!matches)
                            continue;

                        if (exp.Rva != 0)
                            return other.PeFile.LoadedImageBase + exp.Rva;

                        // Forwarder ("DLL.Symbol" or "DLL.#ordinal"): resolve the target like any other import
                        if (!string.IsNullOrEmpty(exp.Forwarder) && forwardDepth < MaxForwarderDepth)
                        {
                            var dot = exp.Forwarder.LastIndexOf('.');
                            if (dot > 0)
                            {
                                var targetDll = exp.Forwarder[..dot] + ".dll";
                                var symbol = exp.Forwarder[(dot + 1)..];
                                PEImportEntry target;
                                if (symbol.StartsWith('#'))
                                {
                                    if (!ushort.TryParse(symbol[1..], out var ordinal))
                                    {
                                        _logger.Warn($"({_module?.ModuleIdentifier}) Malformed export forwarder '{exp.Forwarder}' in {dllName}");
                                        break; // unresolved
                                    }
                                    target = new PEImportEntry { IsByOrdinal = true, Ordinal = ordinal };
                                }
                                else
                                {
                                    target = new PEImportEntry { Name = symbol };
                                }
                                var requested = imp.IsByOrdinal ? $"{dllName}!#{imp.Ordinal}" : $"{dllName}!{imp.Name}";
                                return ResolveImport(targetDll, target, moduleDlls, forwardDepth + 1, forwardedFrom ?? requested);
                            }
                        }
                    }
                }
            }

            var label = imp.IsByOrdinal ? $"{dllName}!#{imp.Ordinal}" : $"{dllName}!{imp.Name}";
            if (forwardedFrom != null)
                label += $" (forwarded from {forwardedFrom})";
            _logger.Warn($"({_module?.ModuleIdentifier}) Unresolved PE32 import: {label}");

            // System DLLs (USER32, ADVAPI32, WS2_32, ...) are stdcall: returning without popping the arguments would leave
            // ESP wrong, so the call fails here like unknown KERNEL32/CRT imports do
            return GetOrCreateThunk(label, _ => throw new NotImplementedException($"Unresolved 32-bit PE32 import called: {label}"));
        }

        private uint ResolveWgServerImport(PEImportEntry imp)
        {
            if (imp.IsByOrdinal)
            {
                // Data variable import?
                if (WgServerVariables.TryGetValue(imp.Ordinal, out var varName))
                    return _memory.GetVariablePointer(varName).ToUInt32();

                // Special WG32 function: struct user *user(int chn)
                if (imp.Ordinal == 1334)
                {
                    return GetOrCreateThunk("WGSERVER.EXE!#1334:user", regs =>
                    {
                        regs.EAX = UserRecordPointer((int)_memory.GetDWord32(regs.ESP + 4u));
                        return 0;
                    });
                }

                if (WgServerFunctions.TryGetValue(imp.Ordinal, out var spec))
                {
                    return GetOrCreateThunk($"WGSERVER.EXE!#{imp.Ordinal}:{spec.Name}",
                        regs => DispatchWgFunction(spec, regs));
                }
            }
            else if (!string.IsNullOrEmpty(imp.Name))
            {
                if (string.Equals(imp.Name, "user", StringComparison.OrdinalIgnoreCase))
                {
                    return GetOrCreateThunk("WGSERVER.EXE!user", regs =>
                    {
                        regs.EAX = UserRecordPointer((int)_memory.GetDWord32(regs.ESP + 4u));
                        return 0;
                    });
                }

                foreach (var spec in WgServerFunctions.Values)
                {
                    if (string.Equals(spec.Name, imp.Name, StringComparison.OrdinalIgnoreCase))
                        return GetOrCreateThunk($"WGSERVER.EXE!{spec.Name}", regs => DispatchWgFunction(spec, regs));
                }

                // Data variable imported by name: the IAT slot gets the variable's address, as the by-ordinal path does
                if (WgServerVariablesByName.TryGetValue(imp.Name, out var variable))
                    return _memory.GetVariablePointer(variable).ToUInt32();
            }

            var label = imp.IsByOrdinal ? $"WGSERVER.EXE!#{imp.Ordinal}" : $"WGSERVER.EXE!{imp.Name}";
            _logger.Warn($"({_module.ModuleIdentifier}) Unmapped WGSERVER.EXE import: {label}");
            return GetOrCreateThunk(label, regs =>
            {
                throw new NotImplementedException($"Unimplemented 32-bit WGSERVER.EXE import: {label}");
            });
        }

        private uint ResolveGalgsblImport(PEImportEntry imp)
        {
            if (imp.IsByOrdinal && GalgsblFunctions.TryGetValue(imp.Ordinal, out var spec))
            {
                return GetOrCreateThunk($"GALGSBL.DLL!#{imp.Ordinal}:{spec.Name}",
                    regs => DispatchWgFunction(spec, regs));
            }

            if (!imp.IsByOrdinal && !string.IsNullOrEmpty(imp.Name))
            {
                foreach (var namedSpec in GalgsblFunctions.Values)
                {
                    if (string.Equals(namedSpec.Name, imp.Name, StringComparison.OrdinalIgnoreCase))
                        return GetOrCreateThunk($"GALGSBL.DLL!{namedSpec.Name}", regs => DispatchWgFunction(namedSpec, regs));
                }
            }

            var label = imp.IsByOrdinal ? $"GALGSBL.DLL!#{imp.Ordinal}" : $"GALGSBL.DLL!{imp.Name}";
            _logger.Warn($"({_module.ModuleIdentifier}) Unmapped GALGSBL.DLL import: {label}");
            return GetOrCreateThunk(label, regs =>
            {
                throw new NotImplementedException($"Unimplemented 32-bit GALGSBL.DLL import: {label}");
            });
        }

        private int DispatchWgFunction(WgFunctionSpec spec, ICpuRegisters regs)
        {
            ExportedModuleBase target = spec.ExportModuleSegment == Galgsbl.Segment
                ? _galgsbl
                : _majorbbs;

            var prevRegs = target.Registers;
            var prevMap = target.ActiveArgMap32;
            target.Registers = regs;
            target.ActiveArgMap32 = spec.ArgMap;
            try
            {
                if (spec.ExportModuleSegment == Galgsbl.Segment)
                    _galgsbl.Invoke(spec.Ordinal16);
                else
                    _majorbbs.Invoke(spec.Ordinal16);

                switch (spec.ReturnKind)
                {
                    case ReturnKind.Int16Signed:
                        regs.EAX = unchecked((uint)(int)(short)regs.AX);
                        break;
                    case ReturnKind.UInt16:
                        regs.EAX = regs.AX;
                        break;
                    case ReturnKind.LongFromDxAx:
                        regs.EAX = ((uint)regs.DX << 16) | regs.AX;
                        break;
                    case ReturnKind.Pointer:
                    case ReturnKind.Void:
                        // Pointer returns already wrote regs.EAX via CpuCore32.SetPointer()
                        break;
                }
            }
            finally
            {
                target.ActiveArgMap32 = prevMap;
                target.Registers = prevRegs;
            }

            return 0; // cdecl: caller cleans stack
        }

        /// <summary>
        ///     Invoked by CpuCore32 when EIP enters the virtual thunk region (0xFE000000..0xFEFFFFFF).
        ///     Returns the number of parameter bytes to pop on return (0 for cdecl, N for stdcall).
        /// </summary>
        public int InvokeThunk(uint thunkAddress, ICpuRegisters registers)
        {
            if (!_thunks.TryGetValue(thunkAddress, out var entry))
                throw new InvalidOperationException($"Unknown 32-bit thunk address 0x{thunkAddress:X8}");

            return entry.Handler(registers);
        }

        private uint GetOrCreateThunk(string key, Func<ICpuRegisters, int> handler)
        {
            if (_allocatedThunksByKey.TryGetValue(key, out var existing))
                return existing;

            var addr = _memory.AllocateThunk();
            _thunks[addr] = new ThunkEntry(key, handler);
            _allocatedThunksByKey[key] = addr;
            return addr;
        }

        // =========================================================================
        // KERNEL32.dll (stdcall — returns argument byte count to clean off stack)
        // =========================================================================

        internal uint ResolveKernel32Import(PEImportEntry imp)
        {
            var name = imp.IsByOrdinal ? $"#{imp.Ordinal}" : imp.Name;
            Func<ICpuRegisters, int> handler = name switch
            {
                "DisableThreadLibraryCalls" => regs =>
                {
                    regs.EAX = 1;
                    return 4;
                },
                "GetCurrentProcessId" => regs =>
                {
                    regs.EAX = Flat32MemoryCore.PROCESS_ID;
                    return 0;
                },
                "GetCurrentThreadId" => regs =>
                {
                    regs.EAX = Flat32MemoryCore.THREAD_ID;
                    return 0;
                },
                "GetSystemTimeAsFileTime" => regs =>
                {
                    var ptr = _memory.GetDWord32(regs.ESP + 4u);
                    if (ptr != 0)
                    {
                        var ft = (ulong)_clock.Now.ToFileTimeUtc();
                        _memory.SetDWord32(ptr, (uint)(ft & 0xFFFFFFFF));
                        _memory.SetDWord32(ptr + 4u, (uint)(ft >> 32));
                    }
                    return 4;
                },
                "InitializeSListHead" => regs =>
                {
                    var ptr = _memory.GetDWord32(regs.ESP + 4u);
                    if (ptr != 0)
                    {
                        _memory.SetDWord32(ptr, 0);
                        _memory.SetDWord32(ptr + 4u, 0);
                    }
                    return 4;
                },
                "QueryPerformanceCounter" => regs =>
                {
                    var ptr = _memory.GetDWord32(regs.ESP + 4u);
                    if (ptr != 0)
                    {
                        var ts = (ulong)(ElapsedMilliseconds * (PerformanceFrequency / 1000));
                        _memory.SetDWord32(ptr, (uint)(ts & 0xFFFFFFFF));
                        _memory.SetDWord32(ptr + 4u, (uint)(ts >> 32));
                    }
                    regs.EAX = 1;
                    return 4;
                },
                "QueryPerformanceFrequency" => regs =>
                {
                    var ptr = _memory.GetDWord32(regs.ESP + 4u);
                    if (ptr != 0)
                    {
                        var freq = PerformanceFrequency;
                        _memory.SetDWord32(ptr, (uint)(freq & 0xFFFFFFFF));
                        _memory.SetDWord32(ptr + 4u, (uint)(freq >> 32));
                    }
                    regs.EAX = 1;
                    return 4;
                },
                "IsProcessorFeaturePresent" => regs =>
                {
                    var feature = _memory.GetDWord32(regs.ESP + 4u);
                    // Report CMPXCHG8B(2), SSE(6), RDTSC(8), SSE2(10) as present (no MMX)
                    regs.EAX = feature switch
                    {
                        2 or 6 or 8 or 10 => 1u,
                        _ => 0u
                    };
                    return 4;
                },
                "GetTickCount" => regs =>
                {
                    regs.EAX = unchecked((uint)(ulong)ElapsedMilliseconds); // milliseconds since boot, wrapping like GetTickCount
                    return 0;
                },
                "GetLastError" => regs =>
                {
                    regs.EAX = _lastError;
                    return 0;
                },
                "SetLastError" => regs =>
                {
                    _lastError = _memory.GetDWord32(regs.ESP + 4u);
                    return 4;
                },
                "GetModuleHandleA" => regs =>
                {
                    var lpName = _memory.GetDWord32(regs.ESP + 4u);
                    regs.EAX = lpName == 0 ? HostExeImageBase : FindLoadedModuleBase(ReadCString(lpName));
                    if (regs.EAX == 0)
                        _lastError = 126; // ERROR_MOD_NOT_FOUND
                    return 4;
                },
                "GetProcessHeap" => regs =>
                {
                    regs.EAX = 0x00020000;
                    return 0;
                },
                "HeapAlloc" => regs =>
                {
                    var bytes = _memory.GetDWord32(regs.ESP + 12u);
                    regs.EAX = AllocateHeap32(bytes);
                    return 12;
                },
                "HeapFree" => regs =>
                {
                    _memory.Free(FarPtr.FromUInt32(_memory.GetDWord32(regs.ESP + 12u)));
                    regs.EAX = 1;
                    return 12;
                },
                "HeapReAlloc" => regs =>
                {
                    const uint HEAP_REALLOC_IN_PLACE_ONLY = 0x10;
                    var flags = _memory.GetDWord32(regs.ESP + 8u);
                    var oldPtr = _memory.GetDWord32(regs.ESP + 12u);
                    var bytes = _memory.GetDWord32(regs.ESP + 16u);
                    if ((flags & HEAP_REALLOC_IN_PLACE_ONLY) != 0)
                    {
                        // The caller keeps using oldPtr: resize within the block's size class, or fail without moving it
                        regs.EAX = _memory.TryResizeInPlace(FarPtr.FromUInt32(oldPtr), bytes) ? oldPtr : 0u;
                        if (regs.EAX == 0)
                            _lastError = 8; // ERROR_NOT_ENOUGH_MEMORY
                        return 16;
                    }
                    regs.EAX = ReallocHeap32(oldPtr, bytes);
                    return 16;
                },
                "TlsAlloc" => regs =>
                {
                    var idx = _nextTlsIndex++;
                    _tlsValues[idx] = 0;
                    regs.EAX = idx;
                    return 0;
                },
                "TlsGetValue" => regs =>
                {
                    var idx = _memory.GetDWord32(regs.ESP + 4u);
                    if (_tlsValues.TryGetValue(idx, out var val))
                    {
                        _lastError = 0; // Win32 TlsGetValue clears LastError on success so callers can tell NULL from error
                        regs.EAX = val;
                    }
                    else
                    {
                        _lastError = 87; // ERROR_INVALID_PARAMETER
                        regs.EAX = 0u;
                    }
                    return 4;
                },
                "TlsSetValue" => regs =>
                {
                    var idx = _memory.GetDWord32(regs.ESP + 4u);
                    var val = _memory.GetDWord32(regs.ESP + 8u);
                    if (_tlsValues.ContainsKey(idx))
                    {
                        _tlsValues[idx] = val;
                        regs.EAX = 1;
                    }
                    else
                    {
                        _lastError = 87; // ERROR_INVALID_PARAMETER
                        regs.EAX = 0;
                    }
                    return 8;
                },
                "TlsFree" => regs =>
                {
                    var idx = _memory.GetDWord32(regs.ESP + 4u);
                    if (_tlsValues.Remove(idx))
                    {
                        regs.EAX = 1;
                    }
                    else
                    {
                        _lastError = 87; // ERROR_INVALID_PARAMETER
                        regs.EAX = 0;
                    }
                    return 4;
                },
                "InitializeCriticalSection" => regs =>
                {
                    var ptr = _memory.GetDWord32(regs.ESP + 4u);
                    if (ptr != 0) _memory.FillBytes32(ptr, 24, 0);
                    return 4;
                },
                "InitializeCriticalSectionAndSpinCount" => regs =>
                {
                    var ptr = _memory.GetDWord32(regs.ESP + 4u);
                    if (ptr != 0) _memory.FillBytes32(ptr, 24, 0);
                    regs.EAX = 1;
                    return 8;
                },
                "InitializeCriticalSectionEx" => regs =>
                {
                    var ptr = _memory.GetDWord32(regs.ESP + 4u);
                    if (ptr != 0) _memory.FillBytes32(ptr, 24, 0);
                    regs.EAX = 1;
                    return 12;
                },
                "EnterCriticalSection" or "LeaveCriticalSection" or "DeleteCriticalSection" => regs => 4,
                "InterlockedIncrement" => regs =>
                {
                    var ptr = _memory.GetDWord32(regs.ESP + 4u);
                    var val = _memory.GetDWord32(ptr) + 1u;
                    _memory.SetDWord32(ptr, val);
                    regs.EAX = val;
                    return 4;
                },
                "InterlockedDecrement" => regs =>
                {
                    var ptr = _memory.GetDWord32(regs.ESP + 4u);
                    var val = _memory.GetDWord32(ptr) - 1u;
                    _memory.SetDWord32(ptr, val);
                    regs.EAX = val;
                    return 4;
                },
                "EncodePointer" or "DecodePointer" => regs =>
                {
                    regs.EAX = _memory.GetDWord32(regs.ESP + 4u);
                    return 4;
                },
                "IsDebuggerPresent" => regs =>
                {
                    regs.EAX = 0;
                    return 0;
                },
                "SetUnhandledExceptionFilter" or "UnhandledExceptionFilter" => regs =>
                {
                    regs.EAX = 0;
                    return 4;
                },
                "GetCurrentProcess" => regs =>
                {
                    regs.EAX = 0xFFFFFFFF;
                    return 0;
                },
                // Halting would look like a normal return to the host (module still enabled, EAX taken as a result):
                // treat it as the crash it is, so Execute32 reports it, disables the module and unwinds nested calls
                "TerminateProcess" => regs =>
                    throw new InvalidOperationException(
                        $"Module called TerminateProcess(exit code {_memory.GetDWord32(regs.ESP + 8u)})"),
                "GetACP" => regs =>
                {
                    regs.EAX = 437;
                    return 0;
                },
                //KERNEL32 is stdcall, so an unknown function's argument bytes can't be popped correctly;
                //fail loudly rather than return with a corrupted ESP
                _ => _ => throw new NotImplementedException($"Unimplemented 32-bit KERNEL32.dll import: {name}")
            };
            return GetOrCreateThunk($"KERNEL32.dll!{name}", handler);
        }

        // =========================================================================
        // VCRUNTIME140.dll (cdecl — caller cleans stack)
        // =========================================================================

        private uint ResolveVcRuntimeImport(PEImportEntry imp)
        {
            var name = imp.IsByOrdinal ? $"#{imp.Ordinal}" : imp.Name;
            Func<ICpuRegisters, int> handler = name switch
            {
                "memset" => regs =>
                {
                    var dst = _memory.GetDWord32(regs.ESP + 4u);
                    var val = (byte)_memory.GetDWord32(regs.ESP + 8u);
                    var count = CheckedBulkCount(_memory.GetDWord32(regs.ESP + 12u), dst, "memset");
                    _memory.FillBytes32(dst, count, val);
                    regs.EAX = dst;
                    return 0;
                },
                "memcpy" or "memmove" => regs =>
                {
                    // CopyBytes32 is overlap-safe, so it serves memcpy and memmove alike
                    var dst = _memory.GetDWord32(regs.ESP + 4u);
                    var src = _memory.GetDWord32(regs.ESP + 8u);
                    var count = CheckedBulkCount(_memory.GetDWord32(regs.ESP + 12u), dst, "memcpy");
                    if (count > 0 && dst != src)
                        _memory.CopyBytes32(dst, src, count);
                    regs.EAX = dst;
                    return 0;
                },
                "memcmp" => regs =>
                {
                    var a = _memory.GetDWord32(regs.ESP + 4u);
                    var b = _memory.GetDWord32(regs.ESP + 8u);
                    var count = _memory.GetDWord32(regs.ESP + 12u);
                    int cmp = 0;
                    for (uint i = 0; i < count; i++)
                    {
                        var ba = _memory.GetByte32(a + i);
                        var bb = _memory.GetByte32(b + i);
                        if (ba != bb)
                        {
                            cmp = ba < bb ? -1 : 1;
                            break;
                        }
                    }
                    regs.EAX = unchecked((uint)cmp);
                    return 0;
                },
                "memchr" => regs =>
                {
                    var ptr = _memory.GetDWord32(regs.ESP + 4u);
                    var val = (byte)_memory.GetDWord32(regs.ESP + 8u);
                    var count = _memory.GetDWord32(regs.ESP + 12u);
                    regs.EAX = 0;
                    for (uint i = 0; i < count; i++)
                    {
                        if (_memory.GetByte32(ptr + i) == val)
                        {
                            regs.EAX = ptr + i;
                            break;
                        }
                    }
                    return 0;
                },
                "strchr" => CrtStrChr,
                "strrchr" => CrtStrRChr,
                "strstr" => CrtStrStr,
                "__std_type_info_destroy_list" => regs => 0,
                "_except_handler4_common" => regs =>
                {
                    regs.EAX = 1; // ExceptionContinueSearch
                    return 0;
                },
                "_purecall" => _ => throw new InvalidOperationException("Pure virtual function call (_purecall)"),
                //Returning 0 from an unknown function (an exception throw, fopen, a pointer return) lets the module run on
                //in a corrupt state, so fail at the call, as KERNEL32 does
                _ => _ => throw new NotImplementedException($"Unimplemented 32-bit CRT/VCRUNTIME import: {name}")
            };
            return GetOrCreateThunk($"VCRUNTIME140.dll!{name}", handler);
        }

        // =========================================================================
        // UCRT / api-ms-win-crt-* / MSVCRT (cdecl — caller cleans stack)
        // =========================================================================

        internal uint ResolveCrtImport(PEImportEntry imp)
        {
            var name = imp.IsByOrdinal ? $"#{imp.Ordinal}" : imp.Name;
            Func<ICpuRegisters, int> handler = name switch
            {
                // Character classification & conversion
                "isdigit" => regs => { var c = (int)_memory.GetDWord32(regs.ESP + 4u); regs.EAX = (c >= '0' && c <= '9') ? 1u : 0u; return 0; },
                "isalpha" => regs => { var c = (int)_memory.GetDWord32(regs.ESP + 4u); regs.EAX = ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) ? 1u : 0u; return 0; },
                "isalnum" => regs => { var c = (int)_memory.GetDWord32(regs.ESP + 4u); regs.EAX = ((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) ? 1u : 0u; return 0; },
                "isspace" => regs => { var c = (int)_memory.GetDWord32(regs.ESP + 4u); regs.EAX = (c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\v' || c == '\f') ? 1u : 0u; return 0; },
                "isupper" => regs => { var c = (int)_memory.GetDWord32(regs.ESP + 4u); regs.EAX = (c >= 'A' && c <= 'Z') ? 1u : 0u; return 0; },
                "islower" => regs => { var c = (int)_memory.GetDWord32(regs.ESP + 4u); regs.EAX = (c >= 'a' && c <= 'z') ? 1u : 0u; return 0; },
                "isxdigit" => regs => { var c = (int)_memory.GetDWord32(regs.ESP + 4u); regs.EAX = ((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f')) ? 1u : 0u; return 0; },
                "isprint" => regs => { var c = (int)_memory.GetDWord32(regs.ESP + 4u); regs.EAX = (c >= 0x20 && c <= 0x7E) ? 1u : 0u; return 0; },
                "iscntrl" => regs => { var c = (int)_memory.GetDWord32(regs.ESP + 4u); regs.EAX = ((c >= 0 && c < 0x20) || c == 0x7F) ? 1u : 0u; return 0; },
                "ispunct" => regs => { var c = (int)_memory.GetDWord32(regs.ESP + 4u); regs.EAX = (c >= 0x21 && c <= 0x7E && !((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))) ? 1u : 0u; return 0; },
                "toupper" => regs => { var c = (int)_memory.GetDWord32(regs.ESP + 4u); regs.EAX = (uint)((c >= 'a' && c <= 'z') ? (c - 32) : c); return 0; },
                "tolower" => regs => { var c = (int)_memory.GetDWord32(regs.ESP + 4u); regs.EAX = (uint)((c >= 'A' && c <= 'Z') ? (c + 32) : c); return 0; },

                // String functions
                "strlen" => regs =>
                {
                    var s = _memory.GetDWord32(regs.ESP + 4u);
                    uint len = 0;
                    while (_memory.GetByte32(s + len) != 0) len++;
                    regs.EAX = len;
                    return 0;
                },
                "strcpy" => regs =>
                {
                    var dst = _memory.GetDWord32(regs.ESP + 4u);
                    var src = _memory.GetDWord32(regs.ESP + 8u);
                    uint i = 0;
                    byte b;
                    do { b = _memory.GetByte32(src + i); _memory.SetByte32(dst + i, b); i++; } while (b != 0);
                    regs.EAX = dst;
                    return 0;
                },
                "strncpy" => regs =>
                {
                    var dst = _memory.GetDWord32(regs.ESP + 4u);
                    var src = _memory.GetDWord32(regs.ESP + 8u);
                    var n = _memory.GetDWord32(regs.ESP + 12u);
                    uint i = 0;
                    for (; i < n; i++)
                    {
                        var b = _memory.GetByte32(src + i);
                        _memory.SetByte32(dst + i, b);
                        if (b == 0) { i++; break; }
                    }
                    for (; i < n; i++) _memory.SetByte32(dst + i, 0);
                    regs.EAX = dst;
                    return 0;
                },
                "strcat" => regs =>
                {
                    var dst = _memory.GetDWord32(regs.ESP + 4u);
                    var src = _memory.GetDWord32(regs.ESP + 8u);
                    uint end = 0;
                    while (_memory.GetByte32(dst + end) != 0) end++;
                    uint i = 0;
                    byte b;
                    do { b = _memory.GetByte32(src + i); _memory.SetByte32(dst + end + i, b); i++; } while (b != 0);
                    regs.EAX = dst;
                    return 0;
                },
                "strcmp" => regs =>
                {
                    var a = _memory.GetDWord32(regs.ESP + 4u);
                    var b = _memory.GetDWord32(regs.ESP + 8u);
                    regs.EAX = unchecked((uint)CompareStrings(a, b, uint.MaxValue, ignoreCase: false));
                    return 0;
                },
                "strncmp" => regs =>
                {
                    var a = _memory.GetDWord32(regs.ESP + 4u);
                    var b = _memory.GetDWord32(regs.ESP + 8u);
                    var n = _memory.GetDWord32(regs.ESP + 12u);
                    regs.EAX = unchecked((uint)CompareStrings(a, b, n, ignoreCase: false));
                    return 0;
                },
                "_stricmp" or "stricmp" => regs =>
                {
                    var a = _memory.GetDWord32(regs.ESP + 4u);
                    var b = _memory.GetDWord32(regs.ESP + 8u);
                    regs.EAX = unchecked((uint)CompareStrings(a, b, uint.MaxValue, ignoreCase: true));
                    return 0;
                },
                "_strnicmp" or "strnicmp" => regs =>
                {
                    var a = _memory.GetDWord32(regs.ESP + 4u);
                    var b = _memory.GetDWord32(regs.ESP + 8u);
                    var n = _memory.GetDWord32(regs.ESP + 12u);
                    regs.EAX = unchecked((uint)CompareStrings(a, b, n, ignoreCase: true));
                    return 0;
                },
                "strchr" => CrtStrChr,
                "strrchr" => CrtStrRChr,
                "strstr" => CrtStrStr,

                // Numeric conversions
                "atoi" or "atol" => regs =>
                {
                    // C isspace/isdigit in the C locale: ASCII only (.NET's TrimStart/IsDigit accept more)
                    var s = ReadCString(_memory.GetDWord32(regs.ESP + 4u));
                    var start = 0;
                    while (start < s.Length && IsAsciiSpace(s[start])) start++;
                    s = s.Substring(start);
                    int val = 0;
                    var neg = false;
                    var idx = 0;
                    if (idx < s.Length && (s[idx] == '-' || s[idx] == '+'))
                    {
                        neg = s[idx] == '-';
                        idx++;
                    }
                    while (idx < s.Length && char.IsAsciiDigit(s[idx]))
                    {
                        val = val * 10 + (s[idx] - '0');
                        idx++;
                    }
                    regs.EAX = unchecked((uint)(neg ? -val : val));
                    return 0;
                },

                // Heap
                "malloc" => regs =>
                {
                    var size = _memory.GetDWord32(regs.ESP + 4u);
                    regs.EAX = AllocateHeap32(size);
                    return 0;
                },
                "calloc" => regs =>
                {
                    var count = _memory.GetDWord32(regs.ESP + 4u);
                    var size = _memory.GetDWord32(regs.ESP + 8u);
                    var total = (ulong)count * size;
                    // An overflowing count * size must fail, not wrap to a small block (heap memory is zeroed)
                    regs.EAX = total > uint.MaxValue ? 0u : AllocateHeap32((uint)total);
                    return 0;
                },
                "realloc" => regs =>
                {
                    var oldPtr = _memory.GetDWord32(regs.ESP + 4u);
                    var size = _memory.GetDWord32(regs.ESP + 8u);
                    if (size == 0 && oldPtr != 0)
                    {
                        // MSVC realloc(p, 0) frees p and returns NULL
                        _memory.Free(FarPtr.FromUInt32(oldPtr));
                        regs.EAX = 0;
                        return 0;
                    }
                    regs.EAX = ReallocHeap32(oldPtr, size);
                    return 0;
                },
                "free" => regs =>
                {
                    _memory.Free(FarPtr.FromUInt32(_memory.GetDWord32(regs.ESP + 4u)));
                    return 0;
                },

                // UCRT stdio
                "__stdio_common_vsprintf" => regs =>
                {
                    // (uint64 options, char *buf, size_t count, const char *fmt, _locale_t loc, va_list args)
                    var options = _memory.GetQWord32(regs.ESP + 4u);
                    var buf = _memory.GetDWord32(regs.ESP + 12u);
                    var count = _memory.GetDWord32(regs.ESP + 16u);
                    var fmt = _memory.GetDWord32(regs.ESP + 20u);
                    var vaList = _memory.GetDWord32(regs.ESP + 28u);
                    var mode = (options & CRT_PRINTF_STANDARD_SNPRINTF_BEHAVIOR) != 0 ? SprintfMode.Standard
                        : (options & CRT_PRINTF_LEGACY_VSPRINTF_NULL_TERMINATION) != 0 ? SprintfMode.Legacy
                        : SprintfMode.TerminatedTruncation;
                    regs.EAX = unchecked((uint)DoVsprintf(buf, count, fmt, vaList, mode));
                    return 0;
                },
                "__stdio_common_vsprintf_s" => regs =>
                {
                    var buf = _memory.GetDWord32(regs.ESP + 12u);
                    var count = _memory.GetDWord32(regs.ESP + 16u);
                    var fmt = _memory.GetDWord32(regs.ESP + 20u);
                    var vaList = _memory.GetDWord32(regs.ESP + 28u);
                    regs.EAX = unchecked((uint)DoVsprintf(buf, count, fmt, vaList, SprintfMode.Secure));
                    return 0;
                },
                "__stdio_common_vsscanf" => regs =>
                {
                    // (uint64 options, const char *buf, size_t count, const char *fmt, _locale_t loc, va_list args)
                    var options = _memory.GetQWord32(regs.ESP + 4u);
                    var buf = _memory.GetDWord32(regs.ESP + 12u);
                    var count = _memory.GetDWord32(regs.ESP + 16u);
                    var fmt = _memory.GetDWord32(regs.ESP + 20u);
                    var vaList = _memory.GetDWord32(regs.ESP + 28u);
                    var secure = (options & CRT_SCANF_SECURECRT) != 0;
                    regs.EAX = unchecked((uint)DoVsscanf(buf, count, fmt, vaList, secure));
                    return 0;
                },
                "sprintf" => regs =>
                {
                    var buf = _memory.GetDWord32(regs.ESP + 4u);
                    var fmt = _memory.GetDWord32(regs.ESP + 8u);
                    regs.EAX = unchecked((uint)DoVsprintf(buf, uint.MaxValue, fmt, regs.ESP + 12u));
                    return 0;
                },
                "vsprintf" => regs =>
                {
                    var buf = _memory.GetDWord32(regs.ESP + 4u);
                    var fmt = _memory.GetDWord32(regs.ESP + 8u);
                    var vaList = _memory.GetDWord32(regs.ESP + 12u);
                    regs.EAX = unchecked((uint)DoVsprintf(buf, uint.MaxValue, fmt, vaList));
                    return 0;
                },
                "snprintf" or "_snprintf" => regs =>
                {
                    var buf = _memory.GetDWord32(regs.ESP + 4u);
                    var count = _memory.GetDWord32(regs.ESP + 8u);
                    var fmt = _memory.GetDWord32(regs.ESP + 12u);
                    var mode = name == "snprintf" ? SprintfMode.Standard : SprintfMode.Legacy;
                    regs.EAX = unchecked((uint)DoVsprintf(buf, count, fmt, regs.ESP + 16u, mode));
                    return 0;
                },
                "sscanf" or "sscanf_s" => regs =>
                {
                    var buf = _memory.GetDWord32(regs.ESP + 4u);
                    var fmt = _memory.GetDWord32(regs.ESP + 8u);
                    regs.EAX = unchecked((uint)DoVsscanf(buf, uint.MaxValue, fmt, regs.ESP + 12u, secure: name == "sscanf_s"));
                    return 0;
                },

                // UCRT runtime init / shutdown
                "_initterm" => regs =>
                {
                    var start = _memory.GetDWord32(regs.ESP + 4u);
                    var end = _memory.GetDWord32(regs.ESP + 8u);
                    for (var p = start; p < end; p += 4)
                    {
                        var fn = _memory.GetDWord32(p);
                        if (fn == 0)
                            continue;

                        // A crashing initializer throws NestedExecutionCrashedException out of here, ending startup
                        _module.Execute(FarPtr.FromUInt32(fn), ushort.MaxValue, true, true);
                    }
                    return 0;
                },
                "_initterm_e" => regs =>
                {
                    var start = _memory.GetDWord32(regs.ESP + 4u);
                    var end = _memory.GetDWord32(regs.ESP + 8u);
                    uint ret = 0;
                    for (var p = start; p < end; p += 4)
                    {
                        var fn = _memory.GetDWord32(p);
                        if (fn != 0)
                        {
                            var r = _module.Execute(FarPtr.FromUInt32(fn), ushort.MaxValue, true, true);
                            if (r.EAX != 0)
                            {
                                ret = r.EAX;
                                break;
                            }
                        }
                    }
                    regs.EAX = ret;
                    return 0;
                },
                "_initialize_onexit_table" => regs =>
                {
                    var table = _memory.GetDWord32(regs.ESP + 4u);
                    if (table != 0)
                    {
                        // Empty initialized table, as the UCRT leaves it: first == last == end == EncodePointer(nullptr) (0 here,
                        // EncodePointer being the identity). vcruntime's _onexit reads first == -1 as "no module table, use
                        // _crt_atexit", so the old 0xFFFFFFFF sentinel sent a DLL's atexit handlers to the process-wide list.
                        _memory.SetDWord32(table, 0);
                        _memory.SetDWord32(table + 4u, 0);
                        _memory.SetDWord32(table + 8u, 0);
                    }
                    regs.EAX = 0;
                    return 0;
                },
                "_register_onexit_function" => regs =>
                {
                    var table = _memory.GetDWord32(regs.ESP + 4u);
                    var function = _memory.GetDWord32(regs.ESP + 8u);
                    if (!_onexitTables.TryGetValue(table, out var handlers))
                        _onexitTables[table] = handlers = new List<uint>();
                    handlers.Add(function);
                    regs.EAX = 0;
                    return 0;
                },
                "_crt_atexit" => regs =>
                {
                    _processExitHandlers.Add(_memory.GetDWord32(regs.ESP + 4u));
                    regs.EAX = 0;
                    return 0;
                },
                "_execute_onexit_table" => regs =>
                {
                    var table = _memory.GetDWord32(regs.ESP + 4u);
                    if (_onexitTables.TryGetValue(table, out var handlers))
                    {
                        RunExitHandlers(handlers); // runs until empty, including handlers registered meanwhile
                        _onexitTables.Remove(table);
                    }
                    regs.EAX = 0;
                    return 0;
                },
                "_cexit" => regs => 0,
                "_initialize_narrow_environment" or "_configure_narrow_argv" => regs =>
                {
                    regs.EAX = 0;
                    return 0;
                },
                "_seh_filter_dll" => regs =>
                {
                    regs.EAX = 0; // EXCEPTION_CONTINUE_SEARCH
                    return 0;
                },
                //MSVCRT/UCRT also export the memory functions VCRUNTIME140 implements (memcpy, memset, ...): use those,
                //and let VCRUNTIME's resolver fail anything neither knows
                _ => null
            };
            if (handler == null)
                return ResolveVcRuntimeImport(imp);
            return GetOrCreateThunk($"CRT!{name}", handler);
        }

        // =========================================================================
        // CRT Helpers
        // =========================================================================

        /// <summary>
        ///     Load address of one of the module's PE32 DLLs by name (case-insensitive, any path and with or without the
        ///     extension), or 0 if it isn't loaded
        /// </summary>
        private uint FindLoadedModuleBase(string name)
        {
            if (string.IsNullOrEmpty(name))
                return 0;

            var wanted = System.IO.Path.GetFileNameWithoutExtension(name.Replace('\\', '/').Split('/')[^1]);

            // The host executable, the same image GetModuleHandle(NULL) returns
            if (string.Equals(wanted, "WGSERVER", StringComparison.OrdinalIgnoreCase))
                return HostExeImageBase;

            if (_module == null)
                return 0;
            foreach (var dll in _module.ModuleDlls)
            {
                if (dll?.PeFile == null)
                    continue;
                if (string.Equals(System.IO.Path.GetFileNameWithoutExtension(dll.FileName), wanted, StringComparison.OrdinalIgnoreCase))
                    return dll.PeFile.LoadedImageBase;
            }

            return 0;
        }

        /// <summary>
        ///     atexit/static-destructor handlers registered with _register_onexit_function, by table address; the CRT runs
        ///     its table through _execute_onexit_table during DllMain(DLL_PROCESS_DETACH)
        /// </summary>
        private readonly Dictionary<uint, List<uint>> _onexitTables = new();

        /// <summary>
        ///     Handlers registered with _crt_atexit (the process-wide table), run by <see cref="RunProcessExitHandlers"/>
        /// </summary>
        private readonly List<uint> _processExitHandlers = new();

        /// <summary>
        ///     Runs handlers last-registered-first, as atexit does
        /// </summary>
        private void RunExitHandlers(List<uint> handlers)
        {
            // Pop from the end each time: a handler that registers another (atexit inside a destructor) appends to this
            // same list, and the new handler runs next, as when the UCRT re-reads its table
            while (handlers.Count > 0)
            {
                var handler = handlers[^1];
                handlers.RemoveAt(handlers.Count - 1);
                ExecuteRoutine(handler);
                if (_module?.Crashed == true)
                    break; // the module's state can't be trusted any more
            }
        }

        /// <summary>
        ///     Runs a module routine at a flat address (overridable so tests can observe calls without a loaded module)
        /// </summary>
        internal Action<uint> ExecuteRoutine
        {
            get => _executeRoutine ??= address => _module.Execute(FarPtr.FromUInt32(address), ushort.MaxValue, true, true);
            set => _executeRoutine = value;
        }
        private Action<uint> _executeRoutine;

        /// <summary>
        ///     Runs the process-wide atexit handlers (_crt_atexit) once, after every DLL has been detached
        /// </summary>
        public void RunProcessExitHandlers() => RunExitHandlers(_processExitHandlers);

        /// <summary>
        ///     WG32 struct user *user(int chn): the channel's USER32 record, or NULL for a channel outside 0..nterms-1 (a
        ///     pointer past the array would let the module write into whatever host block follows it)
        /// </summary>
        private uint UserRecordPointer(int channel)
        {
            if (channel < 0 || channel >= _majorbbs.UserRecordCount)
            {
                _logger.Warn($"({_module?.ModuleIdentifier}) user({channel}) is outside 0..{_majorbbs.UserRecordCount - 1}; returning NULL");
                return 0;
            }

            return _majorbbs.GetUser32Pointer((ushort)channel).ToUInt32();
        }

        /// <summary>
        ///     Handle GetModuleHandle(NULL) returns: the host process executable (WGSERVER.EXE), not a module DLL. A minimal
        ///     PE header is mapped there so code that reads the EXE's headers finds a valid image.
        /// </summary>
        internal const uint HostExeImageBase = 0x00400000;

        /// <summary>
        ///     Maps a minimal WGSERVER.EXE PE header (MZ, PE signature, i386 COFF header, PE32 optional header, no sections)
        ///     at <see cref="HostExeImageBase"/>. Done when the bridge is created, before any DLL is mapped, so a DLL that
        ///     prefers this base is relocated rather than overwritten.
        /// </summary>
        private void MapHostExeImage()
        {
            if (_memory.HasPage((ushort)(HostExeImageBase >> 16)))
                return;

            _memory.EnsureRange(HostExeImageBase, 0x1000);
            var header = new byte[0x200];
            header[0] = (byte)'M';
            header[1] = (byte)'Z';
            BitConverter.GetBytes(0x40).CopyTo(header, 0x3C);              // e_lfanew
            Encoding.ASCII.GetBytes("PE\0\0").CopyTo(header, 0x40);
            BitConverter.GetBytes((ushort)0x014C).CopyTo(header, 0x44);    // Machine: i386
            BitConverter.GetBytes((ushort)0xE0).CopyTo(header, 0x54);      // SizeOfOptionalHeader
            BitConverter.GetBytes((ushort)0x0102).CopyTo(header, 0x56);    // EXECUTABLE_IMAGE | 32BIT_MACHINE
            const int opt = 0x58;
            BitConverter.GetBytes((ushort)0x010B).CopyTo(header, opt);     // PE32
            BitConverter.GetBytes(HostExeImageBase).CopyTo(header, opt + 28);
            BitConverter.GetBytes(0x1000).CopyTo(header, opt + 32);        // SectionAlignment
            BitConverter.GetBytes(0x200).CopyTo(header, opt + 36);         // FileAlignment
            BitConverter.GetBytes(0x1000).CopyTo(header, opt + 56);        // SizeOfImage
            BitConverter.GetBytes(0x200).CopyTo(header, opt + 60);         // SizeOfHeaders
            BitConverter.GetBytes((ushort)3).CopyTo(header, opt + 68);     // Subsystem: console
            BitConverter.GetBytes(16).CopyTo(header, opt + 92);            // NumberOfRvaAndSizes
            _memory.SetBytes32(HostExeImageBase, header);
        }

        private uint AllocateHeap32(uint bytes)
        {
            var allocSize = Math.Max(bytes, 1u);
            return _memory.Malloc(allocSize).ToUInt32();
        }

        /// <summary>
        ///     Allocates a new block of newSize bytes and copies min(oldSize, newSize) bytes from oldPtr into it
        /// </summary>
        private uint ReallocHeap32(uint oldPtr, uint newSize)
        {
            var newPtr = AllocateHeap32(newSize);
            if (oldPtr == 0 || newPtr == 0)
                return newPtr; // on failure the old block stays valid

            var oldSize = _memory.GetAllocatedMemorySize(FarPtr.FromUInt32(oldPtr));
            if (oldSize < 0)
            {
                // Not a live heap block (static data, or already freed): its size is unknown, so nothing can be copied
                // safely; the module gets a fresh (zeroed) block
                _logger?.Warn($"({_module?.ModuleIdentifier}) realloc of 0x{oldPtr:X8}, which isn't a live heap block; nothing copied");
                return newPtr;
            }

            var copyLen = Math.Min((uint)oldSize, newSize);
            if (copyLen > 0)
                _memory.CopyBytes32(newPtr, oldPtr, (int)copyLen);

            _memory.Free(FarPtr.FromUInt32(oldPtr));
            return newPtr;
        }

        private string ReadCString(uint addr)
        {
            if (addr == 0) return string.Empty;
            var span = _memory.GetString32(addr, stripNull: true);
            return Encoding.ASCII.GetString(span);
        }

        private int CompareStrings(uint a, uint b, uint maxLen, bool ignoreCase)
        {
            for (uint i = 0; i < maxLen; i++)
            {
                var ba = _memory.GetByte32(a + i);
                var bb = _memory.GetByte32(b + i);
                if (ignoreCase)
                {
                    if (ba >= 'A' && ba <= 'Z') ba = (byte)(ba + 32);
                    if (bb >= 'A' && bb <= 'Z') bb = (byte)(bb + 32);
                }
                if (ba != bb)
                    return ba < bb ? -1 : 1;
                if (ba == 0)
                    return 0;
            }
            return 0;
        }

        private int CrtStrChr(ICpuRegisters regs)
        {
            var s = _memory.GetDWord32(regs.ESP + 4u);
            var c = (byte)_memory.GetDWord32(regs.ESP + 8u);
            regs.EAX = 0;
            for (uint i = 0; ; i++)
            {
                var b = _memory.GetByte32(s + i);
                if (b == c) { regs.EAX = s + i; break; }
                if (b == 0) break;
            }
            return 0;
        }

        private int CrtStrRChr(ICpuRegisters regs)
        {
            var s = _memory.GetDWord32(regs.ESP + 4u);
            var c = (byte)_memory.GetDWord32(regs.ESP + 8u);
            uint found = 0;
            for (uint i = 0; ; i++)
            {
                var b = _memory.GetByte32(s + i);
                if (b == c) found = s + i;
                if (b == 0) break;
            }
            regs.EAX = found;
            return 0;
        }

        private int CrtStrStr(ICpuRegisters regs)
        {
            var haystackAddr = _memory.GetDWord32(regs.ESP + 4u);
            var needleAddr = _memory.GetDWord32(regs.ESP + 8u);
            // Compare raw bytes: decoding as ASCII would turn every byte >= 0x80 into '?'
            var needle = _memory.GetString32(needleAddr, stripNull: true).ToArray();
            var haystack = _memory.GetString32(haystackAddr, stripNull: true);
            var idx = haystack.IndexOf(needle);
            regs.EAX = idx >= 0 ? haystackAddr + (uint)idx : 0u;
            return 0;
        }

        /// <summary>
        ///     _CRT_INTERNAL_PRINTF_STANDARD_SNPRINTF_BEHAVIOR in the UCRT options argument (C99 vsnprintf)
        /// </summary>
        private const ulong CRT_PRINTF_STANDARD_SNPRINTF_BEHAVIOR = 1UL << 1;

        /// <summary>
        ///     _CRT_INTERNAL_PRINTF_LEGACY_VSPRINTF_NULL_TERMINATION: the classic _vsnprintf results (see SprintfMode.Legacy)
        /// </summary>
        private const ulong CRT_PRINTF_LEGACY_VSPRINTF_NULL_TERMINATION = 1UL << 0;

        /// <summary>
        ///     _CRT_INTERNAL_SCANF_SECURECRT in the UCRT __stdio_common_vsscanf options argument (sscanf_s / vsscanf_s)
        /// </summary>
        private const ulong CRT_SCANF_SECURECRT = 1UL << 0;

        /// <summary>
        ///     How a counted sprintf handles output that doesn't fit in count bytes (with its terminator)
        /// </summary>
        private enum SprintfMode
        {
            /// <summary>C99 snprintf: truncate to count-1 + NUL, return the full length</summary>
            Standard,
            /// <summary>_snprintf/_vsnprintf: exactly count chars fit without a NUL and return count; longer stores count chars, no NUL, returns -1</summary>
            Legacy,
            /// <summary>_s variants: output that doesn't fit is an error: buf[0] = NUL, return -1</summary>
            Secure,
            /// <summary>
            ///     UCRT options with neither the standard nor the legacy bit: output that doesn't fit (exact fit included) is
            ///     truncated to count-1 chars and NUL-terminated, returning -1, so the buffer is never left unterminated
            /// </summary>
            TerminatedTruncation
        }

        /// <summary>
        ///     A size_t count for a bulk memory operation; past int.MaxValue it can't be a real buffer in the 32-bit
        ///     address space, so it's reported as the access violation the copy would hit
        /// </summary>
        private static int CheckedBulkCount(uint count, uint address, string function)
        {
            if (count > int.MaxValue)
                throw new AccessViolationException($"{function} of 0x{count:X8} bytes at 0x{address:X8} runs past the 32-bit address space");
            return (int)count;
        }

        private int DoVsprintf(uint buf, uint count, uint fmtAddr, uint vaListAddr, SprintfMode mode = SprintfMode.Standard)
        {
            var fmtBytes = _memory.GetString32(fmtAddr, stripNull: true);
            var formatted = PrintfFormatter.Format(
                fmtBytes,
                new PrintfArgumentReader(_memory, FarPtr.FromUInt32(vaListAddr), 0, is32Bit: true),
                _memory,
                page => _memory.IsPageAccessible(page),
                ptr => _logger.Error($"({_module.ModuleIdentifier}) Invalid Pointer in vsprintf: {ptr}"));

            // For _s (Secure) variants, a NULL destination buffer is an invalid parameter; otherwise it's a size query
            if (buf == 0)
                return mode == SprintfMode.Secure ? -1 : formatted.Length;
            if (count == 0)
            {
                return mode switch
                {
                    SprintfMode.Standard => formatted.Length,      // C99: nothing written, full length returned
                    SprintfMode.Legacy or SprintfMode.TerminatedTruncation => formatted.Length == 0 ? 0 : -1,
                    _ => -1                                        // _s: no room is an error
                };
            }

            var length = (uint)formatted.Length;
            if (count == uint.MaxValue || length < count)
            {
                _memory.SetBytes32(buf, formatted);
                _memory.SetByte32(buf + length, 0);
                return formatted.Length;
            }

            switch (mode)
            {
                case SprintfMode.Standard:
                    _memory.SetBytes32(buf, formatted.AsSpan(0, (int)(count - 1)));
                    _memory.SetByte32(buf + count - 1, 0);
                    return formatted.Length;
                case SprintfMode.Legacy:
                    _memory.SetBytes32(buf, formatted.AsSpan(0, (int)count));
                    return length == count ? formatted.Length : -1;
                case SprintfMode.TerminatedTruncation:
                    _memory.SetBytes32(buf, formatted.AsSpan(0, (int)(count - 1)));
                    _memory.SetByte32(buf + count - 1, 0);
                    return -1;
                default:
                    _memory.SetByte32(buf, 0);
                    return -1;
            }
        }

        private int DoVsscanf(uint bufAddr, uint count, uint fmtAddr, uint vaListAddr, bool secure = false)
        {
            if (bufAddr == 0 || fmtAddr == 0) return -1;

            // Read input up to NUL or count bytes
            var sb = new StringBuilder();
            for (uint i = 0; i < count; i++)
            {
                var b = _memory.GetByte32(bufAddr + i);
                if (b == 0) break;
                sb.Append((char)b);
            }

            var input = sb.ToString();
            // Decode format bytes 1:1 via Latin-1 so CP437/high-bit literals and scansets match input bytes without '?' loss
            var fmt = Encoding.Latin1.GetString(_memory.GetString32(fmtAddr, stripNull: true));

            int bi = 0;
            int fi = 0;
            int assigned = 0;
            uint vaCur = vaListAddr;

            while (fi < fmt.Length)
            {
                if (IsAsciiSpace(fmt[fi]))
                {
                    while (fi < fmt.Length && IsAsciiSpace(fmt[fi])) fi++;
                    while (bi < input.Length && IsAsciiSpace(input[bi])) bi++;
                    continue;
                }

                if (fmt[fi] != '%')
                {
                    if (bi >= input.Length)
                        return assigned == 0 ? -1 : assigned;
                    if (input[bi] != fmt[fi])
                        break;
                    bi++;
                    fi++;
                    continue;
                }

                fi++; // skip '%'
                if (fi >= fmt.Length) break;

                if (fmt[fi] == '%')
                {
                    while (bi < input.Length && IsAsciiSpace(input[bi])) bi++;
                    if (bi >= input.Length) return assigned == 0 ? -1 : assigned;
                    if (input[bi] != '%')
                        break;
                    bi++;
                    fi++;
                    continue;
                }

                // Assignment suppression
                var suppress = false;
                if (fmt[fi] == '*') { suppress = true; fi++; }

                // Width
                int width = 0;
                while (fi < fmt.Length && IsAsciiDigit(fmt[fi]))
                {
                    width = width * 10 + (fmt[fi] - '0');
                    fi++;
                }

                // Length modifier
                var lengthMod = 0; // 0=int, -1=short, -2=char, 1=long, 2=long long, 3=long double
                if (fi < fmt.Length && fmt[fi] == 'h')
                {
                    fi++;
                    lengthMod = -1;
                    if (fi < fmt.Length && fmt[fi] == 'h') { fi++; lengthMod = -2; }
                }
                else if (fi < fmt.Length && fmt[fi] == 'l')
                {
                    fi++;
                    lengthMod = 1;
                    if (fi < fmt.Length && fmt[fi] == 'l') { fi++; lengthMod = 2; }
                }
                else if (fi < fmt.Length && fmt[fi] == 'L')
                {
                    fi++;
                    lengthMod = 3;
                }
                else if (fi + 2 < fmt.Length && fmt[fi] == 'I' && fmt[fi + 1] == '6' && fmt[fi + 2] == '4')
                {
                    fi += 3;
                    lengthMod = 2;
                }
                else if (fi + 2 < fmt.Length && fmt[fi] == 'I' && fmt[fi + 1] == '3' && fmt[fi + 2] == '2')
                {
                    fi += 3;
                }
                else if (fi < fmt.Length && fmt[fi] is 'j')
                {
                    fi++;
                    lengthMod = 2;
                }
                else if (fi < fmt.Length && fmt[fi] is 'z' or 't' or 'I')
                {
                    fi++; // size_t / ptrdiff_t: 32-bit
                }

                if (fi >= fmt.Length) break;
                var spec = fmt[fi++];

                if (spec == 'n')
                {
                    if (!suppress)
                    {
                        var outPtr = _memory.GetDWord32(vaCur);
                        vaCur += 4;
                        WriteScannedInt(outPtr, bi, lengthMod);
                    }
                    continue;
                }

                if (spec == 'c')
                {
                    var take = width > 0 ? width : 1;
                    if (bi + take > input.Length) return assigned == 0 ? -1 : assigned;
                    if (!suppress)
                    {
                        var outPtr = _memory.GetDWord32(vaCur);
                        vaCur += 4;
                        uint bufSize = uint.MaxValue;
                        if (secure)
                        {
                            bufSize = _memory.GetDWord32(vaCur);
                            vaCur += 4;
                        }
                        if (outPtr == 0) return -1;
                        if ((uint)take > bufSize)
                        {
                            if (bufSize > 0) _memory.SetByte32(outPtr, 0);
                            break;
                        }
                        for (var k = 0; k < take; k++)
                            _memory.SetByte32(outPtr + (uint)k, (byte)input[bi + k]);
                        assigned++;
                    }
                    bi += take;
                    continue;
                }

                if (spec == '[')
                {
                    // Scanset: [abc], [^abc], []abc] (']' first is literal), ranges a-z; no leading whitespace skip
                    var negate = fi < fmt.Length && fmt[fi] == '^';
                    if (negate) fi++;
                    var set = new HashSet<char>();
                    var first = true;
                    while (fi < fmt.Length && (fmt[fi] != ']' || first))
                    {
                        if (fi + 2 < fmt.Length && fmt[fi + 1] == '-' && fmt[fi + 2] != ']')
                        {
                            for (var ch = fmt[fi]; ch <= fmt[fi + 2]; ch++)
                                set.Add(ch);
                            fi += 3;
                        }
                        else
                        {
                            set.Add(fmt[fi++]);
                        }
                        first = false;
                    }
                    if (fi < fmt.Length) fi++; // closing ']'

                    if (bi >= input.Length) return assigned == 0 ? -1 : assigned;
                    var start = bi;
                    var maxEnd = width > 0 ? Math.Min(input.Length, bi + width) : input.Length;
                    while (bi < maxEnd && set.Contains(input[bi]) != negate) bi++;
                    if (bi == start) break;
                    if (!suppress)
                    {
                        var outPtr = _memory.GetDWord32(vaCur);
                        vaCur += 4;
                        uint bufSize = uint.MaxValue;
                        if (secure)
                        {
                            bufSize = _memory.GetDWord32(vaCur);
                            vaCur += 4;
                        }
                        if (outPtr == 0) return -1;
                        if ((uint)(bi - start) >= bufSize)
                        {
                            if (bufSize > 0) _memory.SetByte32(outPtr, 0);
                            break;
                        }
                        uint k = 0;
                        for (var q = start; q < bi; q++, k++)
                            _memory.SetByte32(outPtr + k, (byte)input[q]);
                        _memory.SetByte32(outPtr + k, 0);
                        assigned++;
                    }
                    continue;
                }

                // Skip leading ASCII whitespace for all other specifiers
                while (bi < input.Length && IsAsciiSpace(input[bi])) bi++;
                if (bi >= input.Length) return assigned == 0 ? -1 : assigned;

                if (spec is 'f' or 'F' or 'e' or 'E' or 'g' or 'G' or 'a' or 'A')
                {
                    var maxEnd = width > 0 ? Math.Min(input.Length, bi + width) : input.Length;
                    var end = ScanFloatToken(input, bi, maxEnd);
                    if (end == bi) break;
                    var text = input.Substring(bi, end - bi);
                    double value;
                    if (IsHexFloat(text))
                        value = ParseHexFloat(text);
                    else if (text.Length >= 3 && char.IsLetter(text[^1]) && !IsAsciiDigit(text[0]) && text[0] != '.')
                        value = ParseSpecialFloat(text);
                    else
                        value = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
                    bi = end;
                    if (!suppress)
                    {
                        var outPtr = _memory.GetDWord32(vaCur);
                        vaCur += 4;
                        // MSVC long double is double; float otherwise
                        if (lengthMod is 1 or 3)
                            _memory.SetQWord32(outPtr, BitConverter.DoubleToUInt64Bits(value));
                        else
                            _memory.SetDWord32(outPtr, BitConverter.SingleToUInt32Bits((float)value));
                        assigned++;
                    }
                    continue;
                }

                if (spec == 's')
                {
                    var start = bi;
                    var maxEnd = width > 0 ? Math.Min(input.Length, bi + width) : input.Length;
                    while (bi < maxEnd && !IsAsciiSpace(input[bi])) bi++;
                    if (bi == start) break;
                    if (!suppress)
                    {
                        var outPtr = _memory.GetDWord32(vaCur);
                        vaCur += 4;
                        uint bufSize = uint.MaxValue;
                        if (secure)
                        {
                            bufSize = _memory.GetDWord32(vaCur);
                            vaCur += 4;
                        }
                        if (outPtr == 0) return -1;
                        if ((uint)(bi - start) >= bufSize)
                        {
                            if (bufSize > 0) _memory.SetByte32(outPtr, 0);
                            break;
                        }
                        uint k = 0;
                        for (var p = start; p < bi; p++, k++)
                            _memory.SetByte32(outPtr + k, (byte)input[p]);
                        _memory.SetByte32(outPtr + k, 0);
                        assigned++;
                    }
                    continue;
                }

                if (spec is 'd' or 'i' or 'u' or 'x' or 'X' or 'o' or 'p')
                {
                    var maxEnd = width > 0 ? Math.Min(input.Length, bi + width) : input.Length;
                    var pos = bi;
                    var neg = false;
                    if (pos < maxEnd && (input[pos] == '+' || input[pos] == '-'))
                    {
                        neg = input[pos] == '-';
                        pos++;
                    }

                    int radix = spec switch
                    {
                        'x' or 'X' or 'p' => 16,
                        'o' => 8,
                        'd' or 'u' => 10,
                        _ => 0 // 'i' auto-detect
                    };

                    if (radix == 0)
                    {
                        if (pos + 2 < maxEnd && input[pos] == '0' && (input[pos + 1] == 'x' || input[pos + 1] == 'X') &&
                            HexDigitValue(input[pos + 2]) >= 0)
                        {
                            radix = 16;
                            pos += 2;
                        }
                        else if (pos < maxEnd && input[pos] == '0')
                        {
                            radix = 8;
                        }
                        else
                        {
                            radix = 10;
                        }
                    }
                    else if (radix == 16 && pos + 2 < maxEnd && input[pos] == '0' && (input[pos + 1] == 'x' || input[pos + 1] == 'X') &&
                             HexDigitValue(input[pos + 2]) >= 0)
                    {
                        // "0x" is only a prefix when a hex digit follows; otherwise the "0" alone is the number
                        pos += 2;
                    }

                    var digitStart = pos;
                    ulong acc = 0;
                    while (pos < maxEnd)
                    {
                        var d = HexDigitValue(input[pos]);
                        if (d < 0 || d >= radix) break;
                        acc = acc * (ulong)radix + (ulong)d;
                        pos++;
                    }

                    if (pos == digitStart) break;
                    bi = pos;

                    var finalVal = neg ? unchecked((long)(0UL - acc)) : unchecked((long)acc);
                    if (!suppress)
                    {
                        var outPtr = _memory.GetDWord32(vaCur);
                        vaCur += 4;
                        WriteScannedInt(outPtr, finalVal, lengthMod);
                        assigned++;
                    }
                    continue;
                }

                _logger.Warn($"({_module?.ModuleIdentifier}) sscanf: unsupported conversion '%{spec}' in \"{fmt}\"; stopping after {assigned} assignments");
                break;
            }

            return assigned;
        }

        private static bool IsAsciiSpace(char c) => c == ' ' || (c >= '\t' && c <= '\r');
        private static bool IsAsciiDigit(char c) => c >= '0' && c <= '9';

        /// <summary>
        ///     End of the longest strtod-style floating point token at input[start..maxEnd): optional sign, then decimal or
        ///     0x-prefixed hex digits with optional '.' and exponent; or inf/infinity/nan. Returns start when there is no number.
        /// </summary>
        private static int ScanFloatToken(string input, int start, int maxEnd)
        {
            var pos = start;
            if (pos < maxEnd && (input[pos] == '+' || input[pos] == '-')) pos++;

            foreach (var word in new[] { "infinity", "inf", "nan" })
            {
                if (pos + word.Length <= maxEnd && string.Compare(input, pos, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0)
                    return pos + word.Length;
            }

            // C99 hexadecimal floating-point: [+-]0[xX]hex[.hex][pP[+-]dec]
            if (pos + 1 < maxEnd && input[pos] == '0' && (input[pos + 1] == 'x' || input[pos + 1] == 'X'))
            {
                var hexPos = pos + 2;
                var hexDigits = 0;
                while (hexPos < maxEnd && HexDigitValue(input[hexPos]) >= 0) { hexPos++; hexDigits++; }
                if (hexPos < maxEnd && input[hexPos] == '.')
                {
                    hexPos++;
                    while (hexPos < maxEnd && HexDigitValue(input[hexPos]) >= 0) { hexPos++; hexDigits++; }
                }

                if (hexDigits > 0)
                {
                    if (hexPos < maxEnd && (input[hexPos] == 'p' || input[hexPos] == 'P'))
                    {
                        var exp = hexPos + 1;
                        if (exp < maxEnd && (input[exp] == '+' || input[exp] == '-')) exp++;
                        var expDigits = exp;
                        while (exp < maxEnd && IsAsciiDigit(input[exp])) exp++;
                        if (exp > expDigits)
                            hexPos = exp;
                    }
                    return hexPos;
                }
            }

            var digits = 0;
            while (pos < maxEnd && IsAsciiDigit(input[pos])) { pos++; digits++; }
            if (pos < maxEnd && input[pos] == '.')
            {
                pos++;
                while (pos < maxEnd && IsAsciiDigit(input[pos])) { pos++; digits++; }
            }
            if (digits == 0)
                return start;

            if (pos < maxEnd && (input[pos] == 'e' || input[pos] == 'E'))
            {
                var exp = pos + 1;
                if (exp < maxEnd && (input[exp] == '+' || input[exp] == '-')) exp++;
                var expDigits = exp;
                while (exp < maxEnd && IsAsciiDigit(input[exp])) exp++;
                if (exp > expDigits)
                    pos = exp; // only consume the exponent if it has digits
            }

            return pos;
        }

        private static bool IsHexFloat(string text)
        {
            var i = (text.Length > 0 && (text[0] == '+' || text[0] == '-')) ? 1 : 0;
            return i + 1 < text.Length && text[i] == '0' && (text[i + 1] == 'x' || text[i + 1] == 'X');
        }

        private static double ParseHexFloat(string text)
        {
            var i = 0;
            var negative = false;
            if (i < text.Length && (text[i] == '+' || text[i] == '-'))
            {
                negative = text[i] == '-';
                i++;
            }
            i += 2; // skip "0x"

            // Accumulate up to 15 significant hex digits (57..60 bits > 53-bit double significand) + sticky bit
            ulong mantissa = 0;
            var sigDigits = 0;
            long binExp = 0;
            var inFrac = false;
            while (i < text.Length)
            {
                if (text[i] == '.' && !inFrac)
                {
                    inFrac = true;
                    i++;
                    continue;
                }

                var d = HexDigitValue(text[i]);
                if (d < 0) break;
                i++;

                if (sigDigits == 0)
                {
                    if (d == 0)
                    {
                        if (inFrac && binExp > -1_000_000_000L) binExp -= 4;
                        continue;
                    }

                    mantissa = (ulong)d;
                    sigDigits = 1;
                    if (inFrac) binExp -= 4;
                }
                else if (sigDigits < 15)
                {
                    mantissa = (mantissa << 4) | (uint)d;
                    sigDigits++;
                    if (inFrac) binExp -= 4;
                }
                else
                {
                    if (d != 0) mantissa |= 1UL;
                    if (!inFrac && binExp < 1_000_000_000L) binExp += 4;
                }
            }

            if (mantissa == 0)
                return negative ? -0.0 : 0.0;

            if (i < text.Length && (text[i] == 'p' || text[i] == 'P'))
            {
                i++;
                var expNeg = false;
                if (i < text.Length && (text[i] == '+' || text[i] == '-'))
                {
                    expNeg = text[i] == '-';
                    i++;
                }

                long expMag = 0;
                const long MaxExpMag = 1_000_000_000L;
                while (i < text.Length && IsAsciiDigit(text[i]))
                {
                    if (expMag < MaxExpMag)
                        expMag = expMag * 10 + (text[i] - '0');
                    i++;
                }

                binExp += expNeg ? -expMag : expMag;
            }

            var result = Math.ScaleB((double)mantissa, (int)Math.Clamp(binExp, -4096L, 4096L));
            return negative ? -result : result;
        }

        private static double ParseSpecialFloat(string text)
        {
            var negative = text[0] == '-';
            var body = text.TrimStart('+', '-');
            var value = body.StartsWith("n", StringComparison.OrdinalIgnoreCase) ? double.NaN : double.PositiveInfinity;
            return negative ? -value : value;
        }

        private void WriteScannedInt(uint addr, long value, int lengthMod)
        {
            switch (lengthMod)
            {
                case -2:
                    _memory.SetByte32(addr, (byte)value);
                    break;
                case -1:
                    _memory.SetWord32(addr, (ushort)value);
                    break;
                case 2:
                    _memory.SetDWord32(addr, (uint)(value & 0xFFFFFFFF));
                    _memory.SetDWord32(addr + 4u, (uint)((ulong)value >> 32));
                    break;
                default:
                    _memory.SetDWord32(addr, (uint)value);
                    break;
            }
        }

        private static int HexDigitValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }
    }
}
