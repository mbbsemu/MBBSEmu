using MBBSEmu.CPU;
using MBBSEmu.Date;
using MBBSEmu.Disassembler;
using MBBSEmu.DOS.Structs;
using MBBSEmu.HostProcess.ExecutionUnits;
using MBBSEmu.HostProcess.ExportedModules;
using MBBSEmu.HostProcess.ExportedModules.Win32;
using MBBSEmu.IO;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using MBBSEmu.Util;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace MBBSEmu.Module
{
    /// <summary>
    ///     The MajorBBS Module Class
    ///
    ///     This contains all information related to the Module that is being loaded into MBBSEmu,
    ///     including:
    ///
    ///     - MDF, MSG, MCF File information
    ///     - DLL File Structure ((N)ew (E)xecutable Format)
    ///     - Full 16-Bit Memory Space for the Module (hence no relocation required)
    ///     - Execution Units for the Module (Multiple CPUs accessing shared memory space, used for subroutines)
    /// </summary>
    public class MbbsModule : IDisposable
    {
        protected readonly IMessageLogger _logger;
        protected readonly IFileUtility _fileUtility;
        private protected readonly IClock _clock;

        /// <summary>
        ///     Module Memory Manager
        /// </summary>
        public IMemoryCore Memory;

        public ProtectedModeMemoryCore ProtectedMemory;

        /// <summary>
        ///     32-bit flat memory core (non-null when Is32Bit is true)
        /// </summary>
        public Flat32MemoryCore FlatMemory;

        /// <summary>
        ///     Win32 / Worldgroup 32-bit import bridge (non-null when Is32Bit is true)
        /// </summary>
        public Win32ExportBridge Win32Bridge;

        /// <summary>
        ///     True when this module's main DLL is a 32-bit Windows PE32 binary
        /// </summary>
        public bool Is32Bit => MainModuleDll?.Is32Bit == true;

        /// <summary>
        ///     Set when an execution of this module crashed (crash report saved). Distinguishes a crashed module from one a
        ///     sysop disabled, which still needs its 32-bit DLLs detached at shutdown.
        /// </summary>
        public bool Crashed { get; private set; }

        /// <summary>
        ///     32-bit DLLs whose DllMain(DLL_PROCESS_ATTACH) succeeded, in attach order: each is owed a
        ///     DLL_PROCESS_DETACH (in reverse order), even if a later DLL's attach fails
        /// </summary>
        public List<MbbsDll> AttachedPe32Dlls { get; } = new();

        private int _executionDepth;

        /// <summary>
        ///     True when the most recent outermost Execute32 call terminated with an unhandled exception.
        ///     Allows callers (e.g. MbbsHost.AddModule) to distinguish a DllMain crash from a pre-disabled module.
        /// </summary>
        internal bool LastExecutionCrashed { get; private set; }

        /// <summary>
        ///     32-bit execution units currently running, innermost last. A nested Execute32 (a callback made while an
        ///     import is being serviced) starts its stack below the innermost unit's live ESP so it can't overlap the
        ///     caller's frames, however deep they are.
        /// </summary>
        private readonly List<ExecutionUnit> _activeExecutionUnits32 = new();

        /// <summary>
        ///     Gap left below the caller's ESP before a nested 32-bit call's stack starts
        /// </summary>
        private const uint NestedStackGap = 0x100;

        /// <summary>
        ///     Minimum stack a nested 32-bit call is given before it's refused as stack exhaustion
        /// </summary>
        private const uint MinimumNestedStack = 0x10000;

        /// <summary>
        ///     Initial stack top for a 32-bit execution: STACK_TOP for an outermost call, otherwise just below the
        ///     calling execution unit's live ESP (16-byte aligned). Throws when that leaves less than MinimumNestedStack.
        /// </summary>
        internal static uint GetExecute32StackTop(uint? callerEsp, int depth)
        {
            if (callerEsp == null)
                return Flat32MemoryCore.STACK_TOP;

            var esp = callerEsp.Value;
            if (esp < Flat32MemoryCore.STACK_LIMIT + NestedStackGap + MinimumNestedStack || esp > Flat32MemoryCore.STACK_END)
                throw new InsufficientExecutionStackException(
                    $"32-bit stack exhausted by nested calls (depth {depth}, caller ESP 0x{esp:X8})");

            return (esp - NestedStackGap) & ~0xFu;
        }

        /// <summary>
        ///     The unique name of the module (same as the DLL name)
        /// </summary>
        public readonly string ModuleIdentifier;

        /// <summary>
        ///     Directory Path of Module
        /// </summary>
        public readonly string ModulePath;

        /// <summary>
        ///     Module Configuration
        /// </summary>
        public ModuleConfiguration ModuleConfig { get; set; }

        /// <summary>
        ///     Module MSG File
        /// </summary>
        public readonly List<MsgFile> Msgs;

        /// <summary>
        ///     Module MDF File
        /// </summary>
        public readonly MdfFile Mdf;

        /// <summary>
        ///     Routine definitions for functions registered via RTKICK
        /// </summary>
        public PointerDictionary<RealTimeRoutine> RtkickRoutines { get; set; }

        /// <summary>
        ///     Routine definitions for functions registered via RTIHDLR
        /// </summary>
        public PointerDictionary<RealTimeRoutine> RtihdlrRoutines { get; set; }

        /// <summary>
        ///     Routine definitions for functions registered via INITASK
        /// </summary>
        public PointerDictionary<RealTimeRoutine> TaskRoutines { get; set; }

        /// <summary>
        ///     Global Command Handler Definitions for modules that register global commands
        /// </summary>
        public List<FarPtr> GlobalCommandHandlers { get; set; }

        /// <summary>
        ///     Description of the Module as Defined by REGISTER_MODULE
        /// </summary>
        public string ModuleDescription { get; set; }

        /// <summary>
        ///     Required DLL's are DLL Files that are referenced by the Module
        /// </summary>
        public List<MbbsDll> ModuleDlls { get; set; }

        /// <summary>
        ///     Helper to always return the main Module DLL (loaded in 0)
        /// </summary>
        public MbbsDll MainModuleDll => ModuleDlls?[0];

        /// <summary>
        ///     Executions Units (EU's) for the Module
        ///
        ///     Execution Units are how subroutines get called without having to mess around with saving/resetting CPU state.
        ///     This way, we can have an execution chain of:
        ///     EU0 -> MAJORBBS.H -> EU1 -> Text Variable Function
        ///
        ///     At no point is the state of EU0 modified (registers), even though they share a common memory core, allowing the stack
        ///     to unwind gracefully and execution to continue without much fuss.
        ///
        ///     Most modules will ever need 1-2 EU's
        /// </summary>
        public Queue<ExecutionUnit> ExecutionUnits { get; set; }

        /// <summary>
        ///     Exported Modules used by the given MajorBBS Module
        ///
        ///     Exported Modules are the libraries exposed by the host process (MAJORBBS) that contain
        ///     the statically linked methods that are imported into the DLL and invoked via EXTERN calls.
        ///
        ///     Each module gets its own set of these Exported Modules since each module as it's own 16-bit address space,
        ///     thus keeping things nice and clean.
        /// </summary>
        public Dictionary<ushort, IExportedModule> ExportedModuleDictionary { get; set; }

        /// <summary>
        ///     Message Center used to send notifications and events to other parts of the system
        /// </summary>
        private readonly IMessagingCenter _messagingCenter;

        /// <summary>
        ///     Constructor for MbbsModule
        /// 
        ///     Pass in an empty/blank moduleIdentifier for a Unit Test/Fake Module
        /// </summary>
        /// <param name="fileUtility"></param>
        /// <param name="clock"></param>
        /// <param name="logger"></param>
        /// <param name="moduleConfig"></param>
        /// <param name="memoryCore">(Optional) Memory Core to be loaded into the Module memory space</param>
        /// <param name="messagingCenter">(Optional) Messaging Center used to notify other threads of events</param>
        public MbbsModule(IFileUtility fileUtility, IClock clock, IMessageLogger logger, ModuleConfiguration moduleConfig, ProtectedModeMemoryCore memoryCore = null, IMessagingCenter messagingCenter = null)
        {

            _fileUtility = fileUtility;
            _logger = logger;
            _clock = clock;

            ModuleConfig = moduleConfig;
            _messagingCenter = messagingCenter;

            ModuleIdentifier = moduleConfig.ModuleIdentifier;

            ModuleDlls = new List<MbbsDll>();

            //Sanitize and setup Path
            if (string.IsNullOrEmpty(moduleConfig.ModulePath))
                moduleConfig.ModulePath = Directory.GetCurrentDirectory();

            if (!Path.EndsInDirectorySeparator(moduleConfig.ModulePath))
                moduleConfig.ModulePath += Path.DirectorySeparatorChar;

            ModulePath = moduleConfig.ModulePath;

            // will be null in tests
            if (string.IsNullOrEmpty(ModuleIdentifier))
            {
                Mdf = MdfFile.createForTest();
                ModuleDlls.Add(new MbbsDll(fileUtility, logger) { File = NEFile.createForTest() });
            }
            else
            {
                //Verify Module Path Exists
                if (!Directory.Exists(ModulePath))
                {
                    _logger.Error($"Unable to find the specified directory for the module {ModuleIdentifier.ToUpper()}: {ModulePath}");
                    _logger.Error("Please verify your Command Line Argument or the path specified in your Module JSON File and try again.");
                    throw new DirectoryNotFoundException($"Unable to locate {ModulePath}");
                }

                //Verify MDF File Exists
                var mdfFile = fileUtility.FindFile(ModulePath, $"{ModuleIdentifier}.MDF");
                var fullMdfFilePath = Path.Combine(ModulePath, mdfFile);
                if (!File.Exists(fullMdfFilePath))
                {
                    _logger.Error($"Unable to locate {fullMdfFilePath}");
                    _logger.Error($"Please verify your Command Line Argument or the Module JSON File to ensure {ModuleIdentifier} is the correct Module Identifier and that the Module is installed properly.");
                    throw new FileNotFoundException($"Unable to locate Module: {fullMdfFilePath}");
                }
                Mdf = new MdfFile(fullMdfFilePath);

                LoadModuleDll(Mdf.DLLFiles[0].Trim());

                if (Mdf.MSGFiles.Count > 0)
                {
                    Msgs = new List<MsgFile>(Mdf.MSGFiles.Count);
                    foreach (var m in Mdf.MSGFiles)
                    {
                        Msgs.Add(new MsgFile(_fileUtility, ModulePath, m));
                    }
                }
            }

            //Set Initial Values
            RtkickRoutines = new PointerDictionary<RealTimeRoutine>();
            RtihdlrRoutines = new PointerDictionary<RealTimeRoutine>();
            TaskRoutines = new PointerDictionary<RealTimeRoutine>();
            GlobalCommandHandlers = new List<FarPtr>();
            ExportedModuleDictionary = new Dictionary<ushort, IExportedModule>(6);
            ExecutionUnits = new Queue<ExecutionUnit>(2);

            if (Is32Bit)
            {
                FlatMemory = new Flat32MemoryCore(logger);
                Memory = FlatMemory;
                ProtectedMemory = null;
            }
            else
            {
                Memory = memoryCore ?? new ProtectedModeMemoryCore(logger);
                ProtectedMemory = (ProtectedModeMemoryCore)Memory;

                //Declare PSP Segment
                var psp = new PSPStruct { NextSegOffset = 0x9FFF, EnvSeg = 0xFFFF };
                ProtectedMemory.AddSegment(0x4000);
                Memory.SetArray(0x4000, 0, psp.Data);

                Memory.AllocateVariable("Int21h-PSP", sizeof(ushort));
                Memory.SetWord("Int21h-PSP", 0x4000);
            }

            //Find _INIT_ values if any
            foreach (var dll in ModuleDlls)
            {
                //If it's a Test, setup a fake _INIT_
                if (string.IsNullOrEmpty(ModuleIdentifier))
                {
                    dll.EntryPoints["_INIT_"] = null;
                    return;
                }

                // 32-bit PE32 _INIT_ entry point is resolved after MapPEImage() sets LoadedImageBase
                if (dll.Is32Bit)
                    continue;

                //Setup _INIT_ Entrypoint
                FarPtr initEntryPointPointer;
                var initResidentName = dll.File.ResidentNameTable.FirstOrDefault(x => x.Name.StartsWith("_INIT__"));
                if (initResidentName == null)
                {
                    //This only happens with MajorMUD -- I have no idea why it's a special little snowflake ¯\_(ツ)_/¯
                    _logger.Warn($"({moduleConfig.ModuleIdentifier}) Unable to locate _INIT_ in Resident Name Table, checking Non-Resident Name Table...");

                    var initNonResidentName = dll.File.NonResidentNameTable.FirstOrDefault(x => x.Name.StartsWith("_INIT__"));

                    if (initNonResidentName == null)
                    {
                        _logger.Error($"Unable to locate _INIT__ entry in Resident Name Table for {dll.File.FileName}");
                        continue;
                    }

                    var initEntryPoint = dll.File.EntryTable.First(x => x.Ordinal == initNonResidentName.IndexIntoEntryTable);

                    initEntryPointPointer = new FarPtr((ushort)(initEntryPoint.SegmentNumber + dll.SegmentOffset), initEntryPoint.Offset);

                }
                else
                {
                    var initEntryPoint = dll.File.EntryTable.First(x => x.Ordinal == initResidentName.IndexIntoEntryTable);
                    initEntryPointPointer = new FarPtr((ushort)(initEntryPoint.SegmentNumber + dll.SegmentOffset), initEntryPoint.Offset);
                }


                _logger.Debug($"({ModuleIdentifier}) Located _INIT__: {initEntryPointPointer}");
                dll.EntryPoints["_INIT_"] = initEntryPointPointer;
            }
        }

        public void Dispose()
        {
            foreach (var unit in ExecutionUnits)
            {
                unit.Dispose();
            }
        }

        /// <summary>
        ///     Tells the module to begin x86 execution at the specified Entry Point
        /// </summary>
        /// <param name="entryPoint">Entry Point where execution will begin</param>
        /// <param name="channelNumber">Channel Number calling for execution</param>
        /// <param name="simulateCallFar">Are we simulating a CALL FAR? This is usually when we're calling a local function pointer</param>
        /// <param name="bypassSetState">Should we bypass setting a startup state? This is true for execution of things like Text Variable processing</param>
        /// <param name="initialStackValues">Initial Stack Values to be pushed to the stack prior to executing (simulating parameters on a method call)</param>
        /// <param name="initialStackPointer">
        ///     Initial Stack Pointer Value. Because EU's share the same memory space, including stack space, we need to sometimes need to manually decrement the
        ///     stack pointer enough to where the stack on the nested call won't overlap with the stack on the parent caller.
        /// </param>
        /// <returns></returns>
        public ICpuRegisters Execute(FarPtr entryPoint, ushort channelNumber, bool simulateCallFar = false, bool bypassSetState = false,
            Queue<ushort> initialStackValues = null, ushort initialStackPointer = CpuCore.STACK_BASE)
        {
            if (Is32Bit)
            {
                //16-bit callers only pass C `int` arguments here (callers passing pointers use Execute32 with a
                //Queue<uint>), so each word is sign-extended to a 32-bit int: -1 (0xFFFF) becomes 0xFFFFFFFF
                Queue<uint> args32 = null;
                if (initialStackValues != null && initialStackValues.Count > 0)
                {
                    args32 = new Queue<uint>(initialStackValues.Count);
                    while (initialStackValues.TryDequeue(out var v))
                        args32.Enqueue((uint)(int)(short)v);
                }
                return Execute32(entryPoint, channelNumber, bypassSetState, args32);
            }

            ICpuRegisters resultRegisters = null;
            ExecutionUnit executionUnit = null;
            try
            {
                //Set the proper DLL making the call based on the Segment
                for (ushort i = 0; i < ModuleDlls.Count; i++)
                {
                    var dll = ModuleDlls[i];
                    if (entryPoint.Segment >= dll.SegmentOffset &&
                        entryPoint.Segment <= (dll.SegmentOffset + dll.File.SegmentTable.Count))

                        foreach (var (_, value) in ExportedModuleDictionary)
                            ((ExportedModuleBase)value).ModuleDll = i;
                }

                //Try to dequeue an execution unit, if one doesn't exist, create a new one
                if (!ExecutionUnits.TryDequeue(out executionUnit))
                {
                    _logger.Debug($"({ModuleIdentifier}) Exhausted execution Units, creating additional");
                    executionUnit = new ExecutionUnit(Memory, _clock, _fileUtility, ExportedModuleDictionary, _logger, ModulePath);
                }

                resultRegisters = executionUnit.Execute(entryPoint, channelNumber, simulateCallFar, bypassSetState, initialStackValues, initialStackPointer);
                ExecutionUnits.Enqueue(executionUnit);
                return resultRegisters;
            }
            catch (Exception e)
            {
                //Set Module Status to Disabled
                ModuleConfig.ModuleEnabled = false;
                Crashed = true;

                //Grab the Registers from the Execution Unit
                var registers = executionUnit?.ModuleCpuRegisters;

                //Call Crash Logger
                var crashReport = new CrashReport(this, registers, e);
                var fileName = crashReport.Save();

                //Notify the Host Process that the Module is Disabled
                //Host process knows that messages to disable module coming from here is a crash event
                _messagingCenter?.Send(this, EnumMessageEvent.DisableModule, ModuleIdentifier);

                //Log the crash
                _logger.Error($"({ModuleIdentifier}) CRASH: {e.Message}");
                _logger.Error($"Crash log saved to: {fileName}");

                //Set AX == 1, we don't return an exit code so it can be gracefully handled by the host process
                return new CpuRegisters { AX = 1, Halt = true };
            }
        }

        /// <summary>
        ///     Executes a 32-bit PE32 routine at the given flat address (encoded in FarPtr)
        ///     with optional 32-bit stack arguments (pushed in queue order: rightmost arg first for cdecl/stdcall).
        /// </summary>
        public ICpuRegisters Execute32(FarPtr entryPoint, ushort channelNumber, bool bypassSetState = false,
            Queue<uint> initialStackValues32 = null)
        {
            ExecutionUnit executionUnit = null;
            var started = false;
            // Captured before anything changes them, and restored in the outer finally however this execution ends
            var savedExportedState = ExportedModuleDictionary.Values.OfType<ExportedModuleBase>()
                .Select(m => (m, m.Registers, m.ActiveArgMap32, m.ModuleDll)).ToList();
            var depth = _executionDepth++;
            if (depth == 0)
                LastExecutionCrashed = false;
            try
            {
                var entryVa = entryPoint.ToUInt32();
                for (ushort i = 0; i < ModuleDlls.Count; i++)
                {
                    var dll = ModuleDlls[i];
                    if (dll.PeFile != null &&
                        entryVa >= dll.PeFile.LoadedImageBase &&
                        entryVa < dll.PeFile.LoadedImageBase + dll.PeFile.SizeOfImage)
                    {
                        foreach (var (_, value) in ExportedModuleDictionary)
                            ((ExportedModuleBase)value).ModuleDll = i;
                        break;
                    }
                }

                if (!ExecutionUnits.TryDequeue(out executionUnit))
                {
                    _logger.Debug($"({ModuleIdentifier}) Exhausted execution Units, creating additional");
                    executionUnit = new ExecutionUnit(Memory, _clock, _fileUtility, ExportedModuleDictionary, _logger, ModulePath, Win32Bridge);
                }

                var stackTop = GetExecute32StackTop(
                    _activeExecutionUnits32.Count > 0 ? _activeExecutionUnits32[^1].ModuleCpuRegisters.ESP : null, depth);

                _activeExecutionUnits32.Add(executionUnit);
                ICpuRegisters resultRegisters;
                try
                {
                    started = true;
                    resultRegisters = executionUnit.Execute32(entryVa, channelNumber, bypassSetState, initialStackValues32, stackTop);
                }
                finally
                {
                    _activeExecutionUnits32.RemoveAt(_activeExecutionUnits32.Count - 1);
                }

                return resultRegisters;
            }
            catch (NestedExecutionCrashedException) when (depth > 0)
            {
                // Already reported by the innermost execution: keep unwinding to the outermost one
                throw;
            }
            catch (NestedExecutionCrashedException)
            {
                // The crash in a nested execution was reported and the module disabled there; the outermost execution
                // just stops, rather than its CPU running on with a bogus return value from the nested call
                LastExecutionCrashed = true;
                return new CpuRegisters { EAX = 1, Halt = true };
            }
            catch (Exception e)
            {
                LastExecutionCrashed = true;
                ModuleConfig.ModuleEnabled = false;
                Crashed = true;
                // A unit taken from the pool still holds its previous run's registers until this run starts
                var registers = started ? executionUnit?.ModuleCpuRegisters : null;
                var crashReport = new CrashReport(this, registers, e);
                var fileName = crashReport.Save();

                _messagingCenter?.Send(this, EnumMessageEvent.DisableModule, ModuleIdentifier);

                _logger.Error($"({ModuleIdentifier}) CRASH: {e.Message}");
                _logger.Error($"Crash log saved to: {fileName}");

                // A nested execution (a callback made while servicing an import) can't just return: the outer CPU would
                // carry on with EAX=1 as the callback's result. Unwind to the outermost execution, which stops.
                if (depth > 0)
                    throw new NestedExecutionCrashedException(e);

                return new CpuRegisters { EAX = 1, Halt = true };
            }
            finally
            {
                _executionDepth--;

                // This execution re-pointed every exported module at its own CPU registers, argument map and DLL; the
                // caller (e.g. an import that made a nested call) carries on with its own, even if setup threw
                foreach (var (exported, registers, argMap, moduleDll) in savedExportedState)
                {
                    exported.Registers = registers;
                    exported.ActiveArgMap32 = argMap;
                    exported.ModuleDll = moduleDll;
                }

                // Back to the pool whether the run finished or crashed (Execute32 resets the CPU before each run)
                if (executionUnit != null)
                    ExecutionUnits.Enqueue(executionUnit);
            }
        }

        /// <summary>
        ///     Loads the specified DLL, and then inspects that DLLs Module Reference Table to import any additional
        ///     references it might require recursively.
        /// </summary>
        /// <param name="dllToLoad"></param>
        private void LoadModuleDll(string dllToLoad)
        {
            var requiredDll = new MbbsDll(_fileUtility, _logger);
            if (!requiredDll.Load(dllToLoad, ModulePath, ModuleConfig.Patches))
            {
                _logger.Error($"Unable to load {dllToLoad}");
                return;
            }

            // A module is either all 16-bit NE or all 32-bit PE32: the two run on different CPU and memory cores
            if (ModuleDlls.Count > 0 && requiredDll.Is32Bit != ModuleDlls[0].Is32Bit)
                throw new InvalidOperationException(
                    $"({ModuleConfig.ModuleIdentifier}) {dllToLoad} is a {(requiredDll.Is32Bit ? "32-bit PE32" : "16-bit NE")} DLL, " +
                    $"but {ModuleDlls[0].FileName} is {(ModuleDlls[0].Is32Bit ? "32-bit PE32" : "16-bit NE")}; mixing them in one module isn't supported");

            if (requiredDll.Is32Bit)
            {
                ModuleDlls.Add(requiredDll);
                _logger.Info($"Loaded 32-bit PE32 DLL {dllToLoad}");

                // Imports and export-forwarder targets: a DLL reached only through a forwarder must be loaded too
                foreach (var importDllName in requiredDll.PeFile.DependencyDllNames)
                {
                    var upper = importDllName.ToUpperInvariant();
                    if (IsSystemOrHostPe32Dll(upper))
                        continue;

                    var baseName = Path.GetFileNameWithoutExtension(importDllName);
                    if (ModuleDlls.All(x => !string.Equals(Path.GetFileNameWithoutExtension(x.FileName), baseName, StringComparison.OrdinalIgnoreCase)))
                    {
                        var found = _fileUtility.FindFile(ModulePath, $"{baseName}.DLL");
                        if (File.Exists(Path.Combine(ModulePath, found)))
                            LoadModuleDll(baseName);
                    }
                }
                return;
            }

            requiredDll.SegmentOffset = (ushort)ModuleDlls.Sum(x => x.File.SegmentTable.Count);
            ModuleDlls.Add(requiredDll);

            _logger.Info($"Loaded {dllToLoad}");

            //Pull records from ModuleReferenceTable that aren't of References handled internally by the emulator
            foreach (var import in ModuleDlls[0].File.ModuleReferenceTable
                .Where(x => GetAllExportedModules().All(e => e != x.Name)).Select(x => x.Name))
            {
                //Only load a dependency if it's not already loaded by a previous library
                if (ModuleDlls.All(x => x.File.FileName.ToUpper().Split('.')[0] != import.ToUpper()))
                    LoadModuleDll(import);
            }
        }

        private static bool IsSystemOrHostPe32Dll(string upperDllName) =>
            upperDllName == "WGSERVER.EXE" ||
            upperDllName == "GALGSBL.DLL" ||
            upperDllName == "KERNEL32.DLL" ||
            upperDllName == "USER32.DLL" ||
            upperDllName == "ADVAPI32.DLL" ||
            upperDllName == "NTDLL.DLL" ||
            upperDllName == "WS2_32.DLL" ||
            upperDllName == "WSOCK32.DLL" ||
            upperDllName.StartsWith("VCRUNTIME", StringComparison.Ordinal) ||
            upperDllName.StartsWith("API-MS-WIN-", StringComparison.Ordinal) ||
            upperDllName.StartsWith("UCRTBASE", StringComparison.Ordinal) ||
            upperDllName.StartsWith("MSVC", StringComparison.Ordinal);

        /// <summary>
        ///     Returns a list of each Class which Implements IExportedModule
        ///
        ///     We use this to not try and import DLL references that are emulated internally
        /// </summary>
        /// <returns></returns>
        private IEnumerable<string> GetAllExportedModules()
        {
            return Assembly.GetExecutingAssembly().GetTypes()
                .Where(x => typeof(IExportedModule).IsAssignableFrom(x) && !x.IsInterface && !x.IsAbstract)
                .Select(x => x.Name.ToUpper()).ToList();
        }
    }
}
