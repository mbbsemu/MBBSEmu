using MBBSEmu.Database.Repositories.Account;
using MBBSEmu.Database.Repositories.AccountKey;
using MBBSEmu.Date;
using MBBSEmu.Disassembler.Artifacts;
using MBBSEmu.DOS;
using MBBSEmu.Extensions;
using MBBSEmu.HostProcess.Enums;
using MBBSEmu.HostProcess.ExportedModules;
using MBBSEmu.HostProcess.ExportedModules.Win32;
using MBBSEmu.HostProcess.GlobalRoutines;
using MBBSEmu.HostProcess.HostRoutines;
using MBBSEmu.HostProcess.Structs;
using MBBSEmu.IO;
using MBBSEmu.Logging;
using MBBSEmu.Memory;
using MBBSEmu.Module;
using MBBSEmu.Reports;
using MBBSEmu.Session;
using MBBSEmu.Session.Attributes;
using MBBSEmu.Session.Enums;
using MBBSEmu.Session.LocalConsole;
using MBBSEmu.Session.Rlogin;
using MBBSEmu.TextVariables;
using MBBSEmu.Util;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace MBBSEmu.HostProcess
{
    /// <summary>
    ///     MbbsHost acts as the Host Process would in MajorBBS or Worldgroup.
    ///
    ///     This is the focal point of all this MBBSEmu, as it handles:
    ///     - Loading Modules
    ///     - Applying Relocation Records for Exported Functions
    ///     - Adding incoming connections to a Channel
    ///     - Processing the main MajorBBS/Worldgroup event loop
    /// </summary>
    public class MbbsHost : IMbbsHost, IDisposable
    {
        public IMessageLogger Logger { get; init; }
        public IClock Clock { get; init; }

        /// <summary>
        ///     Dictionary containing all active Channels
        /// </summary>
        private readonly PointerDictionary<SessionBase> _channelDictionary;

        /// <summary>
        ///     Dictionary containing all added Modules
        /// </summary>
        private readonly Dictionary<string, MbbsModule> _modules;

        /// <summary>
        ///     Dictionary containing all Exported Functions
        /// </summary>
        private readonly Dictionary<string, IExportedModule> _exportedFunctions;

        /// <summary>
        ///     Boolean denoting if the Host is Running or Not
        /// </summary>
        private bool _isRunning;

        /// <summary>
        ///     Stopwatch tracking wall time for Real Time Events
        /// </summary>
        private readonly Stopwatch _realTimeStopwatch;

        /// <summary>
        ///     Host Routines for Non-Module Status (Menus, Signup, etc.)
        /// </summary>
        private readonly IEnumerable<IHostRoutine> _mbbsRoutines;

        /// <summary>
        ///     Routines for Global Commands to be intercepted while logged in
        /// </summary>
        private readonly IEnumerable<IGlobalRoutine> _globalRoutines;

        /// <summary>
        ///     Queue of incoming sessions not added to a Channel yet
        /// </summary>
        private readonly Queue<SessionBase> _incomingSessions;

        /// <summary>
        ///     Configuration Class giving access to the appsettings.json file
        /// </summary>
        private readonly AppSettingsManager _configuration;

        /// <summary>
        ///     Time of day that the cleanup routine will trigger
        /// </summary>
        private readonly TimeSpan _cleanupTime;

        /// <summary>
        ///     Timer that triggers when nightly cleanup should occur
        /// </summary>
        private readonly Timer _cleanupTimer;

        /// <summary>
        ///     Timer that marks the beginning of the nightly cleanup grace period
        /// </summary>
        private readonly Timer _cleanupStartTimer;

        /// <summary>
        ///     Timer that triggers when nightly cleanup warning messages should start
        /// </summary>
        private Timer _cleanupWarningTimer;

        /// <summary>
        ///     Amount of time to start warning before cleanup grace period ends.
        /// </summary>
        private const int CleanupWarningInitialMinutes = 5;

        /// <summary>
        ///     Track minutes left until the nightly cleanup occurs.
        /// </summary>
        private int _cleanupWarningMinutesRemaining = CleanupWarningInitialMinutes;

        /// <summary>
        ///     Amount of time to give as a grace period to logoff after nightly cleanup.
        /// </summary>
        private const int CleanupGracePeriodMinutes = 10;
        private readonly TimeSpan _cleanupGracePeriod = TimeSpan.FromMinutes(CleanupGracePeriodMinutes);


        /// <summary>
        ///     Timer that sets _timerEvent on a set interval, controlled by Timer.Hertz
        /// </summary>
        private readonly Timer _tickTimer;
        private readonly EventWaitHandle _timerEvent;

        /// <summary>
        ///     Flag that controls whether the main loop will perform a nightly cleanup
        /// </summary>
        private bool _performCleanup = false;
        private bool _prepareCleanup = false;
        private EventWaitHandle _cleanupRestartEvent = null;

        /// <summary>
        ///     Global Cache of objects maintained and accessible everywhere within the process
        /// </summary>
        private readonly IGlobalCache _globalCache;

        /// <summary>
        ///     File Utility used for safely handling cross-platform File operations
        /// </summary>
        private readonly IFileUtility _fileUtility;

        /// <summary>
        ///     Modules waiting for the worker thread to load them while the host runs, and whether new requests are
        ///     accepted. Both are guarded by locking the queue.
        /// </summary>
        private readonly Queue<(ModuleConfiguration Configuration, TaskCompletionSource<ModuleLoadResult> Completion)> _moduleLoadRequests = new();
        private bool _acceptingModuleLoads;

        private const string NotRunningMessage = "MBBSEmu isn't running";
        private const string ShuttingDownMessage = "MBBSEmu is shutting down";
        private const string NoMenuKeysMessage = "Every main menu key is in use";
        private const string NotInitializedMessage = "The module didn't initialize";

        /// <summary>
        ///     Main Worker Thread that processes the main loop within MBBSEmu
        /// </summary>
        private Thread _workerThread;

        /// <summary>
        ///     Repository for Account Keys related to Accounts within MBBSEmu
        /// </summary>
        private readonly IAccountKeyRepository _accountKeyRepository;

        /// <summary>
        ///     Repository for the MBBSEmu Accounts Database
        /// </summary>
        private readonly IAccountRepository _accountRepository;

        /// <summary>
        ///     Text Variable Service used to process Global Text Variables
        /// </summary>
        private readonly ITextVariableService _textVariableService;

        /// <summary>
        ///     Message Center used to handle notifications and events from other parts of the system
        /// </summary>
        private readonly IMessagingCenter _messagingCenter;

        public MbbsHost(IClock clock, LogFactory logger, IGlobalCache globalCache, IFileUtility fileUtility, IEnumerable<IHostRoutine> mbbsRoutines, AppSettingsManager configuration, IEnumerable<IGlobalRoutine> globalRoutines, IAccountKeyRepository accountKeyRepository, IAccountRepository accountRepository, PointerDictionary<SessionBase> channelDictionary, ITextVariableService textVariableService, IMessagingCenter messagingCenter)
        {
            Logger = logger.GetLogger<MessageLogger>();
            Clock = clock;
            _globalCache = globalCache;
            _fileUtility = fileUtility;
            _mbbsRoutines = mbbsRoutines;
            _configuration = configuration;
            _globalRoutines = globalRoutines;
            _channelDictionary = channelDictionary;
            _accountKeyRepository = accountKeyRepository;
            _accountRepository = accountRepository;
            _textVariableService = textVariableService;
            _messagingCenter = messagingCenter;

            Logger.Info("Constructing MBBSEmu Host...");

            _modules = new Dictionary<string, MbbsModule>();
            _exportedFunctions = new Dictionary<string, IExportedModule>();
            _realTimeStopwatch = Stopwatch.StartNew();
            _incomingSessions = new Queue<SessionBase>();

            //Setup Cleanup Restart Event
            _cleanupTime = _configuration.CleanupTime;
            var cleanupStartDue = NowUntil(_cleanupTime);
            var cleanupDue = NowUntil(_cleanupTime + _cleanupGracePeriod);
            if (cleanupDue < cleanupStartDue)
                _prepareCleanup = true;
            _cleanupStartTimer = new Timer(_ => _prepareCleanup = true, null, cleanupStartDue, TimeSpan.FromDays(1));
            _cleanupTimer = new Timer(_ => _performCleanup = true, null, cleanupDue, TimeSpan.FromDays(1));
            _cleanupWarningTimer = SetupCleanupWarningTimer();

            if (_configuration.TimerHertz > 0)
            {
                _timerEvent = new AutoResetEvent(true);
                _tickTimer = new Timer(_ => _timerEvent.Set(), this, TimeSpan.Zero, TimeSpan.FromMilliseconds(1000 / configuration.TimerHertz));
            }

            //Setup Text Variables
            _textVariableService.SetVariable("SYSTEM_NAME", () => _configuration.BBSTitle);
            _textVariableService.SetVariable("SYSTEM_COMPANY", () => _configuration.BBSCompanyName);
            _textVariableService.SetVariable("SYSTEM_ADDRESS1", () => _configuration.BBSAddress1);
            _textVariableService.SetVariable("SYSTEM_ADDRESS2", () => _configuration.BBSAddress2);
            _textVariableService.SetVariable("SYSTEM_PHONE", () => _configuration.BBSDataPhone);
            _textVariableService.SetVariable("NUMBER_OF_LINES", () => _configuration.BBSChannels.ToString());
            _textVariableService.SetVariable("DATE", () => Clock.Now.ToString("M/d/yy"));
            _textVariableService.SetVariable("TIME", () => Clock.Now.ToString("t"));
            _textVariableService.SetVariable("TOTAL_ACCOUNTS", () => _accountRepository.GetAccounts().Count().ToString());
            _textVariableService.SetVariable("OTHERS_ONLINE", () => (GetUserSessions().Count - 1).ToString());
            _textVariableService.SetVariable("REG_NUMBER", () => _configuration.GSBLBTURNO);

            //Setup Message Subscribers
            _messagingCenter.Subscribe<SysopGlobal, string>(this, EnumMessageEvent.EnableModule, (sender, moduleId) => { EnableModule(moduleId); });
            _messagingCenter.Subscribe<SysopGlobal, string>(this, EnumMessageEvent.DisableModule, (sender, moduleId) => { DisableModule(moduleId); });
            _messagingCenter.Subscribe<MbbsModule, string>(this, EnumMessageEvent.DisableModule, (sender, moduleId) => { DisableModule(moduleId, true); });
            _messagingCenter.Subscribe<SysopGlobal>(this, EnumMessageEvent.Cleanup, (sender) => { _performCleanup = true; });

            Logger.Info("Constructed MBBSEmu Host!");
        }

        public void Dispose()
        {
            foreach (var module in _modules)
                module.Value.Dispose();

            _modules.Clear();

            // close any Btrieve files (module-owned, and the shared GENBB/ACCBB databases)
            // left open in the global cache
            _globalCache.Dispose();
        }

        /// <summary>
        ///     Starts the MbbsHost Worker Thread
        /// </summary>
        public void Start(List<ModuleConfiguration> moduleConfigurations)
        {
            //Load Modules; one whose initialization fails (e.g. a 32-bit DllMain) is left out rather than stopping startup
            foreach (var m in moduleConfigurations.ToList())
            {
                // A second entry for an identifier that's already loaded is skipped (as LoadModuleNow reports
                // AlreadyLoaded): loading it would replace, and on failure remove, the working module
                if (_modules.Keys.Any(k => string.Equals(k, m.ModuleIdentifier, StringComparison.OrdinalIgnoreCase)))
                {
                    Logger.Error($"({m.ModuleIdentifier}) Duplicate module entry ignored: a module with this identifier is already loaded");
                    moduleConfigurations.Remove(m);
                    continue;
                }

                try
                {
                    AddModule(new MbbsModule(_fileUtility, Clock, Logger, m, null, _messagingCenter));
                }
                catch (Exception e)
                {
                    // Any failure (a DllMain that fails, a malformed PE32 image, NE/PE mixing, an import that won't
                    // resolve) leaves this module out, as LoadModuleNow does for modules loaded later. Duplicates were
                    // skipped above, so anything registered under this identifier is the instance that failed.
                    Logger.Error($"({m.ModuleIdentifier}) Unable to load module: {e.Message}; removing it");
                    moduleConfigurations.Remove(m);
                    RemoveModuleArtifacts(m.ModuleIdentifier);
                }
            }

            //Remove any modules that did not properly initialize
            var modulesToRemove = _modules.Values
                .Where(m => m.MainModuleDll.EntryPoints.Count == 1 && (bool)m.ModuleConfig.ModuleEnabled)
                .Select(m => m.ModuleIdentifier)
                .ToList();

            foreach (var moduleIdentifier in modulesToRemove)
            {
                Logger.Error($"{moduleIdentifier} not properly initialized, removing");
                moduleConfigurations.RemoveAll(x => x.ModuleIdentifier == moduleIdentifier);
                RemoveModuleArtifacts(moduleIdentifier);
            }

            _isRunning = true;

            lock (_moduleLoadRequests)
                _acceptingModuleLoads = true;

            if (_workerThread == null)
            {
                _workerThread = new Thread(WorkerThread);
                _workerThread.Start();
            }
        }

        /// <summary>
        ///     Stops the MbbsHost worker thread
        /// </summary>
        public void Stop()
        {
            _isRunning = false;
            _cleanupStartTimer?.Dispose();
            _cleanupTimer?.Dispose();
            _cleanupWarningTimer?.Dispose();
            _tickTimer?.Dispose();
            // this set must come after _isRunning is set to false, to trigger the exit of the
            // worker thread.
            _timerEvent?.Set();
        }

        public void ScheduleNightlyShutdown(EventWaitHandle eventWaitHandle)
        {
            _cleanupRestartEvent = eventWaitHandle;
            _performCleanup = true;
        }

        public void WaitForShutdown()
        {
            _workerThread.Join();
        }

        private void WaitForNextTick()
        {
            if (_timerEvent == null ||
                _channelDictionary.Values.Any(session => session.DataFromClient.Count > 0 || session.DataToClient.Count > 0 || session.DataToProcess))
                return;

            _timerEvent.WaitOne();
        }

        public void TriggerProcessing() => _timerEvent?.Set();

        /// <summary>
        ///     This is the main MajorBBS/Worldgroup loop similar to how it actually functions with the software itself.
        ///
        ///     Because it was a DOS based software, it did not support threads/tasking, so all the events had to happen in
        ///     serial order as quickly as possible. For compatibility, we've replicated the process here as well.
        /// </summary>
        private void WorkerThread()
        {
            while (_isRunning)
            {
                WaitForNextTick();

                ProcessModuleLoadRequests();

                ProcessNightlyCleanup();

                //Handle Channels
                ProcessIncomingSessions();
                ProcessDisconnects();

                //Process Channel Events
                foreach (var session in _channelDictionary.Values)
                {
                    //byenow() was called for this session: ignore input, disconnect once output is sent
                    if (session.ByeByeDeadline != null)
                    {
                        ProcessByeBye(session);
                        continue;
                    }

                    //Process a single incoming byte from the client session
                    session.ProcessDataFromClient();
                    GsblInput.Synchronize(session);

                    //Run the character through GSBL input processing (btuchi, translation, echo, line assembly)
                    if (session.DataToProcess && !ProcessIncomingCharacter(session))
                    {
                        session.DataToProcess = false;
                        continue;
                    }

                    //Handle GSBL Chain of Events
                    ProcessGSBLInputEvents(session);

                    //Global Command Handler
                    if (session.GetStatus() == EnumUserStatus.CR_TERMINATED_STRING_AVAILABLE && DoGlobalsAttribute.Get(session.SessionState))
                    {
                        //Transfer Input Buffer to Command Buffer, but don't clear it
                        session.InputBuffer.WriteByte(0x0);
                        session.InputCommand = session.InputBuffer.ToArray();

                        //Check for Internal System Globals
                        if (_globalRoutines.Any(g =>
                            g.ProcessCommand(session.InputCommand, session.Channel, _channelDictionary, _modules)))
                        {
                            session.Status.Enqueue(EnumUserStatus.RINGING);
                            session.InputBuffer.SetLength(0);

                            //Redisplay Main Menu prompt after global if session is at Main Menu
                            if (session.SessionState == EnumSessionState.MainMenuInput)
                            {
                                session.SessionState = EnumSessionState.MainMenuInputDisplay;
                            }

                            session.Status.Dequeue();
                            continue;
                        }

                        //Check for Module Globals
                        foreach (var m in _modules.Values.Where(x => x.GlobalCommandHandlers.Any()))
                        {
                            var result = Run(m.ModuleIdentifier,
                                m.GlobalCommandHandlers.First(), session.Channel);

                            //Command Not Processed
                            if (result == 0) continue;

                            //Otherwise dequeue the input status to denote we've handled it
                            session.Status.Dequeue();
                            break;

                        }
                    }

                    switch (session.SessionState)
                    {
                        case EnumSessionState.RloginEnteringModule:
                            {
                                ProcessLONROU_FromRlogin(session);
                                break;
                            }
                        //Initial call to STTROU when a User is Entering a Module
                        case EnumSessionState.EnteringModule:
                            {
                                ProcessSTTROU_EnteringModule(session);
                                break;
                            }

                        //Post-Login Display Routine
                        case EnumSessionState.LoginRoutines:
                            {
                                ProcessLONROU(session);
                                break;
                            }

                        //A Login Routine asked for input: the module handles it like it would in STTROU, except
                        //the input goes to LONROU, until it returns 0 and the next module's Login Routine runs
                        case EnumSessionState.InLoginRoutine:
                            {
                                if (session.GetStatus() == EnumUserStatus.CYCLE || session.GetStatus() == EnumUserStatus.OUTPUT_BUFFER_EMPTY ||
                                    session.GetStatus() == EnumUserStatus.INBLK)
                                {
                                    ProcessSTSROU(session);
                                    break;
                                }

                                if (session.GetStatus() == EnumUserStatus.CR_TERMINATED_STRING_AVAILABLE)
                                {
                                    ProcessLONROU_Input(session);
                                }

                                if (session.SessionState == EnumSessionState.InLoginRoutine && session.PollingRoutine != null)
                                {
                                    session.Status.Enqueue(EnumUserStatus.POLLING_STATUS);
                                    ProcessPollingRoutine(session);
                                    session.Status.Dequeue();
                                }

                                break;
                            }

                        //User is in the module, process all the in-module type of events
                        case EnumSessionState.InModule:
                            {
                                //Did BTUCHI, a trigger block, or a previous command cause a status change?
                                if (session.GetStatus() == EnumUserStatus.CYCLE || session.GetStatus() == EnumUserStatus.OUTPUT_BUFFER_EMPTY ||
                                    session.GetStatus() == EnumUserStatus.INBLK)
                                {
                                    ProcessSTSROU(session);
                                    break;
                                }

                                //User Input Available? Invoke *STTROU
                                if (session.GetStatus() == EnumUserStatus.CR_TERMINATED_STRING_AVAILABLE)
                                {
                                    ProcessSTTROU(session);
                                }

                                //If the channel has been registered with BEGIN_POLLING
                                if (session.PollingRoutine != null)
                                {
                                    session.Status.Enqueue(EnumUserStatus.POLLING_STATUS);
                                    ProcessPollingRoutine(session);
                                    session.Status.Dequeue();
                                }

                                break;
                            }

                        //Check for any other session states, we handle these here as they are
                        //lower priority than handling "in-module" states
                        default:
                            {
                                foreach (var r in _mbbsRoutines)
                                    if (r.ProcessSessionState(session, _modules))
                                        break;

                            }
                            break;
                    }

                    //Mark Data Processing for this Channel as Complete
                    session.DataToProcess = false;

                }

                //Process Timed/Real-Time Events
                ProcessRTKICK();
                ProcessRTIHDLR();
                ProcessSYSCYC();
                ProcessTasks();

                foreach (var c in _channelDictionary.Where(x => x.Value.Status.Count > 0))
                    c.Value.Status.Dequeue();
            }

            RejectModuleLoadRequests();
            Shutdown();
        }

        private void Shutdown()
        {
            Logger.Info("SHUTTING DOWN");

            // kill all active sessions
            foreach (var session in _channelDictionary.Values)
            {
                session.Stop();
            }

            // let modules clean themselves up
            CallModuleRoutine("finrou", module => Logger.Info($"Calling shutdown routine on module {module.ModuleIdentifier}"));
            DetachPe32Modules();

            //clean up modules
            foreach (var module in _modules.Values.ToList())
            {
                RemoveModuleArtifacts(module.ModuleIdentifier);
            }

            // close any Btrieve files (module-owned, and the shared GENBB/ACCBB databases)
            // left open in the global cache
            _globalCache.Dispose();
        }

        private void CallModuleRoutine(string routine, Action<MbbsModule> preRunCallback, ushort channel = ushort.MaxValue,
            int moduleLimit = int.MaxValue)
        {
            foreach (var m in EnabledModules().Take(moduleLimit))
            {
                if (!m.MainModuleDll.EntryPoints.TryGetValue(routine, out var routineEntryPoint)) continue;

                if (IsRoutineRegistered(m, routineEntryPoint))
                {
#if DEBUG
                    Logger.Info($"Calling {routine} on module {m.ModuleIdentifier} for channel {channel}");
#endif

                    preRunCallback?.Invoke(m);

                    Run(m.ModuleIdentifier, routineEntryPoint, channel);
                }
            }
        }

        /// <summary>
        ///     Adds any incoming sessions to an available Channel
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ProcessIncomingSessions()
        {
            while (_incomingSessions.TryDequeue(out var incomingSession))
            {
                incomingSession.Channel = (ushort)_channelDictionary.Allocate(incomingSession);
                SetUserModuleState(incomingSession, incomingSession.UsrPtr.State, incomingSession.UsrPtr.Substt);
                incomingSession.SessionTimer.Start();
                Logger.Info($"Added Session {incomingSession.SessionId} to channel {incomingSession.Channel}");
            }
        }

        /// <summary>
        ///     Removes any channels that have disconnected
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ProcessDisconnects()
        {
            // We only remove channels that are logged off
            RemoveSessions(session =>
                session.SessionState == EnumSessionState.LoggedOff);
        }

        /// <summary>
        ///     Completes a byenow(): discards input, and once all output has been sent (or the deadline passed)
        ///     moves the session to LoggingOffProcessing, which closes the connection; the normal disconnect
        ///     path then runs every module's huprou (MAJORBBS.C finbye() -> imdrop()).
        /// </summary>
        private void ProcessByeBye(SessionBase session)
        {
            //btulok(): no further input is accepted from a channel that is going away
            while (session.DataFromClient.TryTake(out _)) { }
            session.InputBuffer.SetLength(0);

            if (session.SessionState is EnumSessionState.LoggingOffProcessing or EnumSessionState.LoggedOff
                or EnumSessionState.Disconnected)
                return;

            if (session.DataToClient.Count == 0 || Clock.Now >= session.ByeByeDeadline)
            {
                Logger.Info($"Channel {session.Channel} ({session.Username}) disconnected by byenow()");
                session.SessionState = EnumSessionState.LoggingOffProcessing;
            }
        }

        private void RemoveSessions(Predicate<SessionBase> match)
        {
            // for removing channels sequentially, starting with the highest index to not break
            // _channelDictionary
            Stack<ushort> channelsToRemove = new Stack<ushort>();

            //Channel keys can be sparse (0, 2 with nothing at 1), so iterate the keys rather than 0..Count
            foreach (var channel in _channelDictionary.Keys
                         .Where(k => match(_channelDictionary[k]))
                         .OrderBy(k => k))
            {
                channelsToRemove.Push((ushort)channel);
            }

            while (channelsToRemove.Count > 0)
            {
                RemoveSession(channelsToRemove.Pop());
            }
        }

        /// <summary>
        ///     When first entering a module, we need to set a couple first time variables before
        ///     invoking STTROU
        /// </summary>
        /// <param name="session"></param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ProcessSTTROU_EnteringModule(SessionBase session)
        {
            if (session.GetStatus() != EnumUserStatus.CR_TERMINATED_STRING_AVAILABLE)
            {
                session.Status.Clear();
                session.Status.Enqueue(EnumUserStatus.CR_TERMINATED_STRING_AVAILABLE);
            }

            session.SessionState = EnumSessionState.InModule;
            SetUserModuleState(session, session.CurrentModule.MainModuleDll.StateCode, session.UsrPtr.Substt);
            ProcessSTTROU(session);
        }

        /// <summary>
        ///     Invokes routine registered as STTROU during MAJORBBS->REGISTER_MODULE() call
        ///
        ///     Method is invoked any time user enters input and hits ENTER/RETURN
        /// </summary>
        /// <param name="session"></param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ProcessSTTROU(SessionBase session)
        {
            //Transfer Input Buffer to Command Buffer
            //Null terminated already by Global Command Handler
            session.InputCommand = session.InputBuffer.ToArray();
            session.InputBuffer.SetLength(0);

            var result = Run(session.CurrentModule.ModuleIdentifier,
                session.CurrentModule.MainModuleDll.EntryPoints["sttrou"], session.Channel);

            //Finally, display prompt character if one is set
            if (session.PromptCharacter > 0)
                session.SendToClient(new[] { session.PromptCharacter });

            //stt returned an exit code -- we're done
            if (result == 0)
                ExitModule(session);
        }

        /// <summary>
        ///     Invoked when a users STTROU returns 0, which means they're exiting
        ///
        ///     This method handles session, input buffer, and status cleanup returning the
        ///     user to the main menu with a clean session
        /// </summary>
        /// <param name="session"></param>
        private void ExitModule(SessionBase session)
        {
            //Clear VDA
            Array.Clear(session.VDA, 0, Majorbbs.VOLATILE_DATA_SIZE);

            session.SessionState = EnumSessionState.MainMenuDisplay;
            session.CurrentModule = null;
            session.CharacterInterceptor = null;
            session.PromptCharacter = 0;
            session.ResetScreenPauseState();

            //Don't let a module's GSBL input settings (echo off, trigger mode, etc.) follow the user out
            session.GsblInput.Reset();
            session.GsblInput.ClearInput();

            //Reset States
            session.Status.Clear();
            // MajorBBS returns to menu state 0; modules rely on user[].state
            // to exclude departed users from timer-driven processing.
            SetUserModuleState(session, 0, 0);

            //Clear the Input Buffer
            session.InputBuffer.SetLength(0);

            //Clear any data waiting to be processed from the client
            session.InputBuffer.SetLength(0);

            //Is this an Rlogin session and its specific to a module, log them off
            if (session.SessionType == EnumSessionType.Rlogin &&
                !string.IsNullOrEmpty(((RloginSession)session).ModuleIdentifier))
            {
                session.SessionState = EnumSessionState.ConfirmLogoffDisplay;
            }
        }

        private void SetUserModuleState(SessionBase session, short state, short substate)
        {
            session.UsrPtr.State = state;
            session.UsrPtr.Substt = substate;

            // USER is currently private to each module, unlike MajorBBS's
            // shared array. Publish host transitions without replacing other
            // fields or overwriting guest changes on every timer callback.
            foreach (var module in _modules.Values)
            {
                if (module.ExportedModuleDictionary.TryGetValue(Majorbbs.Segment, out var exportedModule) &&
                    exportedModule is Majorbbs majorbbs)
                    majorbbs.SetUserModuleState(session.Channel, state, substate);
            }
        }

        /// <summary>
        ///     Invokes routine registered as LONROU during MAJORBBS->REGISTER_MODULE() call for
        ///     all modules, and then enters module specified by ModuleIdentifier.
        ///
        ///     Executes on the given channel once after a user successfully logs in.
        /// </summary>
        private void ProcessLONROU_FromRlogin(SessionBase session)
        {
            session.OutputEnabled = false; // always disabled for RLogin

            CallModuleRoutine("lonrou", module => BeginLogonRoutine(session, module), session.Channel);
            EndLogonRoutines(session);

            session.SessionState = EnumSessionState.EnteringModule;
            session.OutputEnabled = true;
        }

        /// <summary>
        ///     Invokes routine registered as LONROU during MAJORBBS->REGISTER_MODULE() call
        ///
        ///     Executes on the given channel once after a user successfully logs in.
        /// </summary>
        /// <param name="session"></param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ProcessLONROU(SessionBase session)
        {
            // Only call lonrou if DoLoginRoutine is enabled
            // Previously we called it but just disabled output, but this causes
            // cross-module state corruption when modules call functions like DosGetSegDesc
            if (!_configuration.ModuleDoLoginRoutine)
            {
                EndLogonRoutines(session);
                session.SessionState = EnumSessionState.MainMenuDisplay;
                return;
            }

            RunLogonRoutines(session, 0);
        }

        /// <summary>
        ///     Passes input to the Login Routine that asked for it, then continues with the next module's
        ///     once that routine returns 0
        /// </summary>
        /// <param name="session"></param>
        private void ProcessLONROU_Input(SessionBase session)
        {
            session.InputCommand = session.InputBuffer.ToArray();
            session.InputBuffer.SetLength(0);

            var module = session.CurrentModule;
            if (Run(module.ModuleIdentifier, module.MainModuleDll.EntryPoints["lonrou"], session.Channel) != 0)
                return;

            session.UsrPtr.Substt = 0;
            RunLogonRoutines(session, LogonModules().IndexOf(module) + 1);
        }

        /// <summary>
        ///     Enabled modules, in the order their routines are called
        /// </summary>
        private List<MbbsModule> EnabledModules() => _modules.Values
            .Where(m => (bool)m.ModuleConfig.ModuleEnabled)
            .ToList();

        /// <summary>
        ///     Whether a module routine pointer is set. A 32-bit flat address can have a low word of 0 (0x10010000), so any
        ///     non-null flat pointer counts. A 16-bit routine can start at offset 0 of its code segment (0003:0000), so any
        ///     non-zero segment counts; segment 0 is never code.
        /// </summary>
        internal static bool IsRoutineRegistered(MbbsModule module, FarPtr routine) => module.Is32Bit
            ? !routine.IsNull()
            : routine.Segment != 0;

        /// <summary>
        ///     Modules with a Login Routine, in the order they're called
        /// </summary>
        private List<MbbsModule> LogonModules() => EnabledModules()
            .Where(m => m.MainModuleDll.EntryPoints.TryGetValue("lonrou", out var lonrou) &&
                        IsRoutineRegistered(m, lonrou))
            .ToList();

        /// <summary>
        ///     Calls each module's Login Routine from the given index on, as MajorBBS's cyclon() does.
        ///
        ///     A Login Routine that returns non-zero is waiting for input: the user stays in it (InLoginRoutine)
        ///     and their next line of input goes to that routine. Once every routine is done, the user goes to
        ///     the Main Menu.
        /// </summary>
        /// <param name="session"></param>
        /// <param name="first">Index into LogonModules() to start at</param>
        private void RunLogonRoutines(SessionBase session, int first)
        {
            var modules = LogonModules();
            for (var i = first; i < modules.Count; i++)
            {
                BeginLogonRoutine(session, modules[i]);
                if (Run(modules[i].ModuleIdentifier, modules[i].MainModuleDll.EntryPoints["lonrou"], session.Channel) == 0)
                    continue;

                session.CurrentModule = modules[i];
                session.SessionState = EnumSessionState.InLoginRoutine;
                return;
            }

            EndLogonRoutines(session);
            session.CurrentModule = null;
            session.SessionState = EnumSessionState.MainMenuDisplay;
        }

        /// <summary>
        ///     Sets up the user the way MajorBBS does before calling a module's Login Routine: class SUPLON,
        ///     state set to that module, substt 0, an empty VDA, and the module counted in LogonModuleLimit.
        ///
        ///     Modules can tell a Login Routine call from a STTROU call by the class. Trade Wars 2002 uses one
        ///     routine for both, and with ACTUSR it starts its game menu instead of its logon notice.
        /// </summary>
        /// <param name="session"></param>
        /// <param name="module"></param>
        private void BeginLogonRoutine(SessionBase session, MbbsModule module)
        {
            session.LogonModuleLimit = EnabledModules().IndexOf(module) + 1;
            session.UsrPtr.UserClass = User.SUPLON;
            session.UsrPtr.State = module.MainModuleDll.StateCode;
            session.UsrPtr.Substt = 0;
            Array.Clear(session.VDA, 0, Majorbbs.VOLATILE_DATA_SIZE);
        }

        /// <summary>
        ///     Logon is complete: the user is active, at the Main Menu (state 0)
        /// </summary>
        /// <param name="session"></param>
        private static void EndLogonRoutines(SessionBase session)
        {
            session.LogonModuleLimit = int.MaxValue;
            session.UsrPtr.UserClass = User.ACTUSR;
            session.UsrPtr.State = 0;
            session.UsrPtr.Substt = 0;
        }

        /// <summary>
        ///     When BTUCHE is enabled on a given channel, the registered BTUCHI routine is invoked
        ///     whenever the Echo Buffer to a given channel is empty (after everything that needed to
        ///     be sent, has been sent)
        ///
        ///     The registered BTUCHI routine is invoked with a keycode of -1, denoting the invocation
        ///     came from BTUCHE
        /// </summary>
        /// <param name="session"></param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ProcessEchoEmptyInvoke(SessionBase session)
        {
            session.EchoEmptyInvoke = false;

            //Call BTUCHI when Echo Buffer Is Empty
            var initialStackValues = new Queue<ushort>(2);
            initialStackValues.Enqueue(0xFFFF); //-1 is the keycode passed in
            initialStackValues.Enqueue(session.Channel);

            var _ = Run(session.CurrentModule.ModuleIdentifier,
                session.CharacterInterceptor,
                session.Channel, true,
                initialStackValues);
        }

        /// <summary>
        ///     Invokes routine registered using GSBL->BTUCHI()
        ///
        ///     BTUCHI is a character interceptor method which intercepts every incoming character on a channel
        ///     and returns the character to process in its place, or 0 to discard it
        /// </summary>
        /// <param name="session"></param>
        /// <param name="character">Character received</param>
        /// <returns>The character to process, or 0 if it was discarded</returns>
        private byte InvokeBTUCHI(SessionBase session, byte character)
        {
            //Create Parameters for BTUCHI Routine
            var initialStackValues = new Queue<ushort>(2);
            initialStackValues.Enqueue(character);
            initialStackValues.Enqueue(session.Channel);

            var result = Run(session.CurrentModule.ModuleIdentifier,
                session.CharacterInterceptor,
                session.Channel, true,
                initialStackValues);

            //Only Take the low bytes, as it's the return character and not every routine/compiler
            //would clear out AH before assigning AL
            return (byte)(result & 0xFF);
        }

        /// <summary>
        ///     Invokes routine registered as STSROU during MAJORBBS->REGISTER_MODULE() call
        ///
        ///     The registered STSROU is invoked any time there is a status change or deferred processing
        ///     using a channel Status code of 240 or 5. Most modules that utilize this use it as a method to
        ///     rapidly call the module to perform actions at a calculated interval
        /// </summary>
        /// <param name="session"></param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ProcessSTSROU(SessionBase session)
        {
            Run(session.CurrentModule.ModuleIdentifier, session.CurrentModule.MainModuleDll.EntryPoints["stsrou"],
                session.Channel);
        }

        /// <summary>
        ///     Invokes routine registered during MAJORBBS->BEGIN_POLLING()
        ///
        ///     Method registered using BEGIN_POLLING() is called as often as possible to poll for a specific event
        ///     and will not stop polling until STOP_POLLING() is invoked
        /// </summary>
        /// <param name="session"></param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ProcessPollingRoutine(SessionBase session)
        {
            Run(session.CurrentModule.ModuleIdentifier, session.PollingRoutine, session.Channel,
                true);
        }
        /// <summary>
        ///     Invokes routine registered during MAJORBBS->RTKICK()
        ///
        ///     Methods registered using RTKICK are automatically invoked after a specified delay (in seconds). Methods
        ///     only execute once and are then discarded.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ProcessRTKICK()
        {
            //Check for any rtkick routines
            foreach (var module in _modules.Values.Where(m => (bool)m.ModuleConfig.ModuleEnabled))
            {
                if (module.RtkickRoutines.Count == 0) continue;

                foreach (var (key, value) in module.RtkickRoutines.ToList())
                {
                    if (!value.Executed && value.Elapsed.ElapsedMilliseconds > value.Delay * 1000)
                    {
#if DEBUG
                        Logger.Debug($"Running RTKICK-{key}: {value}");
#endif
                        Run(module.ModuleIdentifier, value, ushort.MaxValue);

                        value.Elapsed.Stop();
                        value.Executed = true;
                        module.RtkickRoutines.Remove(key);
                    }
                }
            }
        }

        /// <summary>
        ///     Invokes routine registered during MAJORBBS->RTIHDLR()
        ///
        ///     Methods registered with RTIHDLR execute at 18hz (every ~55ms) and on the original DOS MajorBBS/Worldgroup
        ///     were executed at the DOS interrupt level. This is why on later Windows versions of worldgroup, any Module
        ///     that relied on RTIHDLR wouldn't work.
        ///
        ///     Unlike RTKICK, methods registered with RTIHDLR() only need to be registered once and will run until the BBS
        ///     is shut down.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ProcessRTIHDLR()
        {
            //Too soon? Bail.
            if (_realTimeStopwatch.ElapsedMilliseconds <= 55) return;

            foreach (var m in _modules.Values.Where(m => (bool)m.ModuleConfig.ModuleEnabled))
            {
                if (m.RtihdlrRoutines.Count == 0) continue;

                foreach (var r in m.RtihdlrRoutines)
                {
                    Run(m.ModuleIdentifier, r.Value, ushort.MaxValue);
                }
            }

            _realTimeStopwatch.Restart();
        }

        /// <summary>
        ///     Processes the routine set to a modules specified SYSCYC Pointer
        /// </summary>
        private void ProcessSYSCYC()
        {
            foreach (var m in _modules.Values.Where(m => (bool)m.ModuleConfig.ModuleEnabled))
            {
                var syscycPointer = m.Memory.GetPointer(m.Memory.GetVariablePointer("SYSCYC"));
                if (syscycPointer == FarPtr.Empty) continue;

                Run(m.ModuleIdentifier, syscycPointer, ushort.MaxValue);
            }
        }

        /// <summary>
        ///     Invokes routine registered during MAJORBBS->INITASK()
        ///
        ///     Similar to BEGIN_POLLING() or RTIHDLR(), methods registered with INITASK() are invoked very quickly as often
        ///     as possible.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ProcessTasks()
        {
            //Run task routines
            foreach (var m in _modules.Values.Where(m => (bool)m.ModuleConfig.ModuleEnabled))
            {
                if (m.TaskRoutines.Count == 0) continue;

                foreach (var r in m.TaskRoutines)
                {
                    var initialStackValues = new Queue<ushort>(1);
                    initialStackValues.Enqueue((ushort)r.Key);
                    Run(m.ModuleIdentifier, r.Value, ushort.MaxValue, false, initialStackValues);
                }
            }
        }

        /// <summary>
        ///     Invokes the BTUCHI routine when the echo buffer has emptied, if BTUCHE enabled it
        /// </summary>
        /// <param name="session"></param>
        private void ProcessGSBLInputEvents(SessionBase session)
        {
            if (session.CharacterInterceptor == null || session.DataToProcess)
                return;

            //Invoke routine registered with BTUCHE if it has been registered and the criteria is met
            if (session.EchoEmptyInvokeEnabled && session.EchoEmptyInvoke)
                ProcessEchoEmptyInvoke(session);
        }

        /// <summary>
        ///     Processes the incoming character from a given channel through GSBL input processing
        ///     (see <see cref="GsblInput"/>), which handles BTUCHI interception, input translation,
        ///     line editing and echo.
        /// </summary>
        /// <param name="session"></param>
        /// <returns>
        ///     TRUE == Data Processed, Continue
        ///     FALSE == Data Processed, Halt Processing on Channel
        /// </returns>
        private bool ProcessIncomingCharacter(SessionBase session)
        {
            //FSD handles its own editing and echo of raw input
            if (session.SessionState is EnumSessionState.InFullScreenDisplay or EnumSessionState.InFullScreenEditor)
                return ProcessIncomingFullScreenCharacter(session);

            var result = GsblInput.ProcessCharacter(session, session.CharacterReceived,
                GsblInput.GetTranslationTable(_globalCache),
                session.CharacterInterceptor == null ? null : c => InvokeBTUCHI(session, c));

            return result != EnumGsblInputResult.InterceptorDropped;
        }

        /// <summary>
        ///     Passes raw input through to the Full Screen Display/Editor, which interprets ANSI key
        ///     sequences and handles its own echo
        /// </summary>
        /// <param name="session"></param>
        /// <returns>
        ///     TRUE == Data Processed, Continue
        ///     FALSE == Data Processed, Halt Processing on Channel
        /// </returns>
        private bool ProcessIncomingFullScreenCharacter(SessionBase session)
        {
            if (session.InputLockout)
                return false;

            if (session.CharacterInterceptor != null)
            {
                var result = InvokeBTUCHI(session, session.CharacterReceived);
                if (result == 0)
                    return false;

                session.CharacterProcessed = result;

                if (session.CharacterProcessed == 0xD)
                {
                    session.Status.Clear();
                    session.Status.Enqueue(EnumUserStatus.CR_TERMINATED_STRING_AVAILABLE);
                }
            }

            switch (session.CharacterReceived)
            {
                //Backspace
                case 127:
                case 0x8:
                    {
                        if (session.InputBuffer.Length > 0)
                        {
                            session.SendToClient(new byte[] { 0x08, 0x20, 0x08 });
                            session.InputBuffer.SetLength(session.InputBuffer.Length - 1);
                        }
                        break;
                    }

                case 0xA: //Ignore Linefeed
                case 0x0: //Ignore Null
                    break;
                default:
                    {
                        //If Secure Echo is on, enforce maximum length
                        if (session.EchoSecureEnabled && session.InputBuffer.Length >= session.ExtUsrAcc.wid)
                            break;

                        if (session.CharacterProcessed > 0)
                            session.InputBuffer.WriteByte(session.CharacterProcessed);

                        break;
                    }
            }

            return true;
        }

        /// <summary>
        ///     Runs the specified EXE file during cleanup by modules that require one
        /// </summary>
        /// <param name="modulePath"></param>
        /// <param name="cmdline"></param>
        private void RunProgram(string modulePath, string cmdline)
        {
            var exe = cmdline.Split(' ')[0];
            var args = cmdline.Split(' ').Skip(1).ToArray();
            exe = Path.ChangeExtension(exe, ".EXE");

            exe = _fileUtility.FindFile(modulePath, exe);

            Logger.Info($"Running auxiliary program: {cmdline}");

            //While the Admin Console owns the terminal, the program's console output goes to the log instead
            var uiActive = ConsoleOwnership.IsUiActive;
            var stdout = uiActive ? new LogLineWriter(line => Logger.Info($"[{exe}] {line}")) : Console.Out;
            var stderr = uiActive ? new LogLineWriter(line => Logger.Error($"[{exe}] {line}")) : Console.Error;

            var runtime = new ExeRuntime(
                            new Disassembler.MZFile(Path.Combine(modulePath, exe)),
                            Clock,
                            Logger,
                            _fileUtility,
                            modulePath,
                            sessionBase: null,
                            new TextReaderStream(uiActive ? TextReader.Null : Console.In),
                            new TextWriterStream(stdout),
                            new TextWriterStream(stderr));
            runtime.Load(args);
            runtime.Run();

            runtime.Dispose();

            if (uiActive)
            {
                stdout.Dispose();
                stderr.Dispose();
            }
        }

        /// <summary>
        ///     Order to run DllMain in: each DLL after the module DLLs it imports (post-order depth-first from the first
        ///     DLL, then any not reached). Names match case-insensitively, with or without extension; imports of DLLs
        ///     that aren't part of the module (system DLLs) are ignored, and import cycles are broken where found.
        /// </summary>
        internal static List<int> DllInitializationOrder(IReadOnlyList<(string Name, IEnumerable<string> Imports)> dlls)
        {
            static string Key(string name) => Path.GetFileNameWithoutExtension(name ?? string.Empty).ToUpperInvariant();

            var indexByName = new Dictionary<string, int>();
            for (var i = 0; i < dlls.Count; i++)
                indexByName.TryAdd(Key(dlls[i].Name), i);

            var order = new List<int>(dlls.Count);
            var state = new byte[dlls.Count]; // 0 = unvisited, 1 = visiting, 2 = done

            void Visit(int i)
            {
                if (state[i] != 0)
                    return; // done, or a cycle back to a DLL being visited
                state[i] = 1;
                foreach (var import in dlls[i].Imports)
                {
                    if (indexByName.TryGetValue(Key(import), out var dependency))
                        Visit(dependency);
                }
                state[i] = 2;
                order.Add(i);
            }

            for (var i = 0; i < dlls.Count; i++)
                Visit(i);
            return order;
        }

        /// <summary>
        ///     Unloads enabled 32-bit modules the way Windows does at process exit: DllMain(DLL_PROCESS_DETACH) for each DLL in
        ///     reverse initialization order (the CRT runs the DLL's atexit handlers and static destructors there), then the
        ///     process-wide _crt_atexit handlers
        /// </summary>
        private void DetachPe32Modules()
        {
            // Every module whose DLLs attached is owed a detach, including one a sysop disabled; only a crashed module
            // (whose state can't be trusted) is skipped
            foreach (var module in _modules.Values.Where(m => m.Is32Bit && m.Win32Bridge != null && m.AttachedPe32Dlls.Count > 0 && !m.Crashed).ToList())
                DetachPe32Dlls(module);
        }

        /// <summary>
        ///     Sends DllMain(DLL_PROCESS_DETACH) to the module's attached DLLs in reverse attach order, then runs the
        ///     process-wide atexit handlers. A crash here (a faulting static destructor) still writes a crash report, but
        ///     doesn't leave the module disabled in its configuration for the next start or the nightly reload.
        /// </summary>
        private static void DetachPe32Dlls(MbbsModule module)
        {
            var enabledBefore = module.ModuleConfig.ModuleEnabled;

            for (var i = module.AttachedPe32Dlls.Count - 1; i >= 0 && !module.Crashed; i--)
            {
                var dll = module.AttachedPe32Dlls[i];
                var dllMainVa = dll.PeFile.LoadedImageBase + dll.PeFile.AddressOfEntryPoint;
                var args = new Queue<uint>(new[] { 0u, 0u, dll.PeFile.LoadedImageBase }); // DLL_PROCESS_DETACH = 0
                module.Execute32(FarPtr.FromUInt32(dllMainVa), ushort.MaxValue, bypassSetState: true, initialStackValues32: args);
            }
            module.AttachedPe32Dlls.Clear();

            if (!module.Crashed)
                module.Win32Bridge.RunProcessExitHandlers();

            module.ModuleConfig.ModuleEnabled = enabledBefore;
        }

        /// <summary>
        ///     Adds the specified module to the MBBS Host
        ///
        ///     This includes:
        ///     - Patching Relocation Information for Exported Modules
        ///     - Setting up Module Memory and loading Disassembly
        ///     - Executing Module "_INIT_" routine
        /// </summary>
        /// <param name="module"></param>
        public void AddModule(MbbsModule module)
        {
            Logger.Info($"({module.ModuleIdentifier}) Adding Module...");
            Logger.Info($"({module.ModuleIdentifier}) CRC32: {module.MainModuleDll.CRC32}");

            //Setup Exported Modules
            module.ExportedModuleDictionary.Add(Majorbbs.Segment, GetFunctions(module, "MAJORBBS"));
            module.ExportedModuleDictionary.Add(Galgsbl.Segment, GetFunctions(module, "GALGSBL"));
            module.ExportedModuleDictionary.Add(Phapi.Segment, GetFunctions(module, "PHAPI"));
            module.ExportedModuleDictionary.Add(Galme.Segment, GetFunctions(module, "GALME"));
            module.ExportedModuleDictionary.Add(Doscalls.Segment, GetFunctions(module, "DOSCALLS"));
            module.ExportedModuleDictionary.Add(Galmsg.Segment, GetFunctions(module, "GALMSG"));

            if (module.Is32Bit)
            {
                module.Win32Bridge = new Win32ExportBridge(
                    module,
                    module.FlatMemory,
                    (Majorbbs)module.ExportedModuleDictionary[Majorbbs.Segment],
                    (Galgsbl)module.ExportedModuleDictionary[Galgsbl.Segment],
                    Logger,
                    Clock);

                for (var i = 0; i < module.ModuleDlls.Count; i++)
                {
                    var dll = module.ModuleDlls[i];
                    if (i == 0)
                        _modules[module.ModuleIdentifier] = module;

                    var loadBase = module.FlatMemory.MapPEImage(dll.PeFile);
                    Logger.Debug($"({module.ModuleIdentifier}:{dll.FileName}) PE32 image mapped at 0x{loadBase:X8} ({dll.PeFile.SizeOfImage} bytes)");

                    dll.StateCode = (short)(_modules.Count * 10 + i);

                    var initExport = dll.PeFile.Exports.FirstOrDefault(x =>
                        x.Rva != 0 &&
                        !string.IsNullOrEmpty(x.Name) &&
                        x.Name.StartsWith("_INIT__", StringComparison.OrdinalIgnoreCase));
                    if (initExport != null)
                    {
                        var initPtr = FarPtr.FromUInt32(loadBase + initExport.Rva);
                        Logger.Debug($"({module.ModuleIdentifier}) Located 32-bit _INIT__: {initExport.Name} at 0x{initPtr.ToUInt32():X8}");
                        dll.EntryPoints["_INIT_"] = initPtr;
                    }
                    else if (i == 0)
                    {
                        // Without _INIT_ the module never registers itself, and the "not properly initialized" checks
                        // (which look for exactly one entry point) wouldn't catch it
                        throw new ModuleInitializationException(
                            $"({module.ModuleIdentifier}) Unable to locate _INIT__ export in main PE32 DLL {dll.FileName}");
                    }
                }

                // Resolve PE32 IATs across all loaded DLLs
                foreach (var dll in module.ModuleDlls)
                    module.Win32Bridge.ResolveImports(dll.PeFile, module.ModuleDlls);

                // Run DllMain(hinstDLL, DLL_PROCESS_ATTACH = 1, lpvReserved = 0), dependencies first like the Windows
                // loader, so a DLL's static initializers can call into peers whose CRT is already set up
                var initializationOrder = DllInitializationOrder(module.ModuleDlls
                    .Select(d => (d.FileName, d.PeFile?.DependencyDllNames ?? Enumerable.Empty<string>()))
                    .ToList());
                foreach (var dll in initializationOrder.Select(i => module.ModuleDlls[i]))
                {
                    if (dll.PeFile.AddressOfEntryPoint != 0)
                    {
                        var dllMainVa = dll.PeFile.LoadedImageBase + dll.PeFile.AddressOfEntryPoint;
                        var args = new Queue<uint>(new[] { 0u, 1u, dll.PeFile.LoadedImageBase });
                        var dllMainResult = module.Execute32(FarPtr.FromUInt32(dllMainVa), ushort.MaxValue, bypassSetState: true, initialStackValues32: args);

                        //DllMain returning FALSE, or crashing (Execute32 sets LastExecutionCrashed and disables the module),
                        //means the CRT isn't initialized: running _INIT_ on top of that would only crash again against half-initialized state
                        if (module.LastExecutionCrashed || dllMainResult.EAX == 0)
                        {
                            // DLLs that already attached (and may have registered atexit handlers or opened files in their
                            // initializers) still get their DLL_PROCESS_DETACH, unless the module crashed
                            if (!module.Crashed)
                                DetachPe32Dlls(module);

                            module.ModuleConfig.ModuleEnabled = false;
                            throw new ModuleInitializationException(
                                $"({module.ModuleIdentifier}:{dll.FileName}) DllMain failed (EAX={dllMainResult.EAX}); _INIT_ not run");
                        }

                        module.AttachedPe32Dlls.Add(dll);
                    }
                }
            }
            else
            {
                //Patch Relocation Information to Bytecode
                PatchRelocation(module);

                //Run Segments through AOT Decompiler & add them to Memory
                for (var i = 0; i < module.ModuleDlls.Count; i++)
                {
                    var dll = module.ModuleDlls[i];

                    //Only add the main module to the Modules List
                    if (i == 0)
                        _modules[module.ModuleIdentifier] = module;

                    foreach (var seg in dll.File.SegmentTable)
                    {
                        var originalOrdinal = seg.Ordinal;
                        seg.Ordinal += dll.SegmentOffset;
                        module.ProtectedMemory.AddSegment(seg);
                        Logger.Debug($"({module.ModuleIdentifier}:{dll.File.FileName}:{originalOrdinal}) Segment {seg.Ordinal} ({seg.Data.Length} bytes) loaded!");
                    }

                    dll.StateCode = (short)(_modules.Count * 10 + i);
                }
            }

            //Run INIT
            foreach (var dll in module.ModuleDlls.OrderBy(m => m.FileName))
            {
                if (!dll.EntryPoints.TryGetValue("_INIT_", out var entryPointer))
                    continue;

                foreach (var bbsup in module.Mdf.BBSUp)
                    RunProgram(module.ModulePath, bbsup);

                Run(module.ModuleIdentifier, entryPointer, ushort.MaxValue);
            }

            Logger.Info($"({module.ModuleIdentifier}) Module Added!");
        }

        public Task<ModuleLoadResult> LoadModule(ModuleConfiguration moduleConfiguration)
        {
            //Completions run their continuations elsewhere, so nothing waiting on a load runs on the worker thread
            var completion = new TaskCompletionSource<ModuleLoadResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_moduleLoadRequests)
            {
                if (!_acceptingModuleLoads)
                    return Task.FromResult(Failed(moduleConfiguration.ModuleIdentifier, NotRunningMessage));

                _moduleLoadRequests.Enqueue((moduleConfiguration, completion));
            }

            TriggerProcessing();
            return completion.Task;
        }

        /// <summary>
        ///     Loads the modules requested since the last iteration of the worker loop
        /// </summary>
        private void ProcessModuleLoadRequests()
        {
            while (true)
            {
                (ModuleConfiguration Configuration, TaskCompletionSource<ModuleLoadResult> Completion) request;
                lock (_moduleLoadRequests)
                {
                    if (!_moduleLoadRequests.TryDequeue(out request))
                        return;
                }

                request.Completion.SetResult(LoadModuleNow(request.Configuration));
            }
        }

        /// <summary>
        ///     Completes every request still waiting once the worker loop has ended, so nobody waits on a load forever
        /// </summary>
        private void RejectModuleLoadRequests()
        {
            List<(ModuleConfiguration Configuration, TaskCompletionSource<ModuleLoadResult> Completion)> pending;
            lock (_moduleLoadRequests)
            {
                _acceptingModuleLoads = false;
                pending = _moduleLoadRequests.ToList();
                _moduleLoadRequests.Clear();
            }

            foreach (var (configuration, completion) in pending)
                completion.SetResult(Failed(configuration.ModuleIdentifier, ShuttingDownMessage));
        }

        /// <summary>
        ///     Loads a module on the worker thread; anything of a module that fails to load is removed again
        /// </summary>
        private ModuleLoadResult LoadModuleNow(ModuleConfiguration configuration)
        {
            var moduleIdentifier = configuration.ModuleIdentifier;

            var loaded = _modules.Values.FirstOrDefault(m =>
                string.Equals(m.ModuleIdentifier, moduleIdentifier, StringComparison.OrdinalIgnoreCase));
            if (loaded != null)
                return new ModuleLoadResult(EnumModuleLoadStatus.AlreadyLoaded, loaded.ModuleIdentifier, ModuleName(loaded),
                    loaded.ModuleConfig.MenuOptionKey, null);

            var modulePath = configuration.ModulePath;
            if (!Directory.Exists(modulePath))
                return new ModuleLoadResult(EnumModuleLoadStatus.NotFound, moduleIdentifier, null, null, modulePath);

            var mdfFile = _fileUtility.FindFile(modulePath, $"{moduleIdentifier}.MDF");
            if (!File.Exists(Path.Combine(modulePath, mdfFile)))
                return new ModuleLoadResult(EnumModuleLoadStatus.NotFound, moduleIdentifier, null, null,
                    Path.Combine(modulePath, $"{moduleIdentifier}.MDF"));

            var usedKeys = _modules.Values.Select(m => m.ModuleConfig.MenuOptionKey).Append(ModuleMenuKeys.LogOffKey).ToList();
            if (string.IsNullOrEmpty(configuration.MenuOptionKey) ||
                usedKeys.Contains(configuration.MenuOptionKey, StringComparer.OrdinalIgnoreCase))
            {
                configuration.MenuOptionKey = ModuleMenuKeys.Next(usedKeys);
                if (configuration.MenuOptionKey == null)
                    return Failed(moduleIdentifier, NoMenuKeysMessage);
            }

            configuration.ModuleEnabled ??= true;

            MbbsModule module;
            try
            {
                module = new MbbsModule(_fileUtility, Clock, Logger, configuration, null, _messagingCenter);
                AddModule(module);
            }
            catch (Exception e)
            {
                Logger.Error($"({moduleIdentifier}) Unable to load module: {e.Message}");
                RemoveModuleArtifacts(moduleIdentifier);
                return Failed(moduleIdentifier, e.Message);
            }

            //The same check Start makes for modules loaded at startup
            if (module.MainModuleDll.EntryPoints.Count == 1 && (bool)configuration.ModuleEnabled)
            {
                Logger.Error($"{moduleIdentifier} not properly initialized, removing");
                RemoveModuleArtifacts(moduleIdentifier);
                return Failed(moduleIdentifier, NotInitializedMessage);
            }

            return new ModuleLoadResult(EnumModuleLoadStatus.Loaded, moduleIdentifier, ModuleName(module),
                configuration.MenuOptionKey, null);
        }

        private static ModuleLoadResult Failed(string moduleIdentifier, string reason) =>
            new(EnumModuleLoadStatus.Failed, moduleIdentifier, null, null, reason);

        /// <summary>
        ///     The description the module registered for the main menu, or its MDF name if it registered none
        /// </summary>
        private static string ModuleName(MbbsModule module) =>
            !string.IsNullOrWhiteSpace(module.ModuleDescription) ? module.ModuleDescription
            : !string.IsNullOrWhiteSpace(module.Mdf?.ModuleName) ? module.Mdf.ModuleName
            : module.ModuleIdentifier;

        /// <summary>
        ///     Gets the Registered instance of the specified Module within the MBBS Host Process
        /// </summary>
        /// <param name="uniqueIdentifier"></param>
        /// <returns></returns>
        public MbbsModule GetModule(string uniqueIdentifier) => _modules[uniqueIdentifier];

        /// <summary>
        ///     Assigns a Channel # to a session and adds it to the Channel Dictionary
        /// </summary>
        /// <param name="session"></param>
        public void AddSession(SessionBase session)
        {
            Logger.Info($"Session {session.SessionId} added to incoming queue");
            _incomingSessions.Enqueue(session);
        }

        /// <summary>
        ///     Removes a Channel # from the Channel Dictionary
        /// </summary>
        /// <param name="channel"></param>
        /// <returns></returns>
        public bool RemoveSession(ushort channel)
        {
            return RemoveSession(channel, true);
        }

        private bool RemoveSession(ushort channel, bool stopSession)
        {
            if (!_channelDictionary.ContainsKey(channel))
            {
                return false;
            }

            Logger.Info($"Removing Channel: {channel}");

            var session = _channelDictionary[channel];

            //As MajorBBS's loscar(): only the modules whose Login Routine the user got to are told of the hangup
            CallModuleRoutine("huprou", preRunCallback: null, channel, session.LogonModuleLimit);

            if (stopSession)
                session.Stop();
            session.SessionState = EnumSessionState.Disconnected;
            SetUserModuleState(session, 0, 0);

            _channelDictionary.Remove(channel);

            return true;
        }

        /// <summary>
        ///     Removes a module and all exported-function objects associated with it from the host process.
        /// </summary>
        /// <param name="moduleIdentifier"></param>
        private void RemoveModuleArtifacts(string moduleIdentifier)
        {
            if (_modules.TryGetValue(moduleIdentifier, out var module))
            {
                // A 32-bit module removed for any reason (e.g. "not properly initialized") after its DLLs attached is
                // still owed DLL_PROCESS_DETACH, so its atexit handlers and static destructors run
                if (module.Is32Bit && module.Win32Bridge != null && module.AttachedPe32Dlls.Count > 0 && !module.Crashed)
                    DetachPe32Dlls(module);

                module.Dispose();
                _modules.Remove(moduleIdentifier);
            }

            // Exact keys ("{id}-{LIBRARY}"): a prefix match would also take another module's, e.g. "GAME-PLUS-MAJORBBS"
            // when removing "GAME"
            var exportedFunctionsToRemove = ExportedLibraryNames
                .Select(library => $"{moduleIdentifier}-{library}")
                .Where(_exportedFunctions.ContainsKey)
                .ToList();

            foreach (var exportedFunctionKey in exportedFunctionsToRemove)
            {
                _exportedFunctions[exportedFunctionKey].Dispose();
                _exportedFunctions.Remove(exportedFunctionKey);
            }
        }

        /// <summary>
        ///     Runs the specified routine in the specified module
        /// </summary>
        /// <param name="moduleName"></param>
        /// <param name="routine"></param>
        /// <param name="channelNumber"></param>
        /// <param name="simulateCallFar"></param>
        /// <param name="initialStackValues"></param>
        private ushort Run(string moduleName, FarPtr routine, ushort channelNumber, bool simulateCallFar = false, Queue<ushort> initialStackValues = null)
        {
            var resultRegisters = _modules[moduleName].Execute(routine, channelNumber, simulateCallFar, false, initialStackValues);

            // AX, not EAX, for 32-bit modules too: module routines (sttrou, lonrou, stsrou, ...) return GBOOL, and a 32-bit
            // module can leave junk in the upper half of EAX (the 32-bit integration tests fail when EAX is used)
            return resultRegisters.AX;
        }

        /// <summary>
        ///     The exported libraries GetFunctions creates per module (its "{id}-{LIBRARY}" keys)
        /// </summary>
        private static readonly string[] ExportedLibraryNames = { "MAJORBBS", "GALGSBL", "PHAPI", "GALME", "DOSCALLS", "GALMSG" };

        /// <summary>
        ///     Returns the specified Exported Module for the specified MajorBBS Module
        ///
        ///     Each Module gets its own copy of the Exported Modules, this module keeps track
        ///     of them using a Dictionary and will create them as needed.
        /// </summary>
        /// <param name="module"></param>
        /// <param name="exportedModule"></param>
        /// <returns></returns>

        private IExportedModule GetFunctions(MbbsModule module, string exportedModule)
        {
            var key = $"{module.ModuleIdentifier}-{exportedModule}";

            if (!_exportedFunctions.TryGetValue(key, out var functions))
            {
                _exportedFunctions[key] = exportedModule switch
                {
                    "MAJORBBS" => new Majorbbs(Clock, Logger, _configuration, _fileUtility, _globalCache, module, _channelDictionary, _accountKeyRepository, _accountRepository, _textVariableService),
                    "GALGSBL" => new Galgsbl(Clock, Logger, _configuration, _fileUtility, _globalCache, module, _channelDictionary, _textVariableService),
                    "DOSCALLS" => new Doscalls(Clock, Logger, _configuration, _fileUtility, _globalCache, module, _channelDictionary, _textVariableService),
                    "GALME" => new Galme(Clock, Logger, _configuration, _fileUtility, _globalCache, module, _channelDictionary, _textVariableService),
                    "PHAPI" => new Phapi(Clock, Logger, _configuration, _fileUtility, _globalCache, module, _channelDictionary, _textVariableService),
                    "GALMSG" => new Galmsg(Clock, Logger, _configuration, _fileUtility, _globalCache, module, _channelDictionary, _textVariableService),
                    _ => throw new Exception($"Unknown Exported Library: {exportedModule}")
                };

                functions = _exportedFunctions[key];
            }

            return functions;
        }

        /// <summary>
        ///     Returns the current list of active User Sessions
        /// </summary>
        /// <returns></returns>
        public IList<SessionBase> GetUserSessions() => _channelDictionary.Values.ToList();

        /// <summary>
        ///     Patches Relocation information from each Code Segment Relocation Records into the Segment Byte Code
        ///
        ///     Because the compiler doesn't know the location in memory of the hosts Exported Modules (Imported when
        ///     viewed from the standpoint of the DLL), it saves the information to the Relocation Records for the
        ///     given Code Segment.
        ///
        ///     The x86 Emulator knows that any CALL FAR to a Segment >= 0xFF00 is an emulated Exported Module and properly
        ///     handles calling the correct Module using the Segment of the target, and the Ordinal of the call using the Offset.
        ///     A relocation record for a call to MAJORBBS->ATOL() would be patched as:
        ///
        ///     CALL FAR 0xFFFF:0x004D
        ///
        ///     Segment & Offset meaning:
        ///     0xFFFF == MAJORBBS
        ///     0x004D == 77, Ordinal for ATOL()
        /// </summary>
        /// <param name="module"></param>
        private void PatchRelocation(MbbsModule module)
        {

            foreach (var dll in module.ModuleDlls)
            {
                //Patch Segment 0 (PHAPI) to just RETF (0xCB)
                dll.File.SegmentTable[0].Data[0] = 0xCB;

                foreach (var s in dll.File.SegmentTable)
                {
                    if (s.RelocationRecords == null || s.RelocationRecords.Count == 0)
                        continue;

                    foreach (var relocationRecord in s.RelocationRecords.Values)
                    {
                        //Ignored Relocation Record
                        if (relocationRecord.TargetTypeValueTuple == null)
                            continue;

                        switch (relocationRecord.TargetTypeValueTuple.Item1)
                        {
                            case EnumRecordsFlag.ImportOrdinalAdditive:
                            case EnumRecordsFlag.ImportOrdinal:
                                {
                                    var nametableOrdinal = relocationRecord.TargetTypeValueTuple.Item2;
                                    var functionOrdinal = relocationRecord.TargetTypeValueTuple.Item3;

                                    var relocationPointer = FarPtr.Empty;
                                    switch (dll.File.ImportedNameTable[nametableOrdinal].Name)
                                    {
                                        case "MAJORBBS":
                                            relocationPointer = new FarPtr(module.ExportedModuleDictionary[Majorbbs.Segment].Invoke(functionOrdinal, true));
                                            break;
                                        case "GALGSBL":
                                            relocationPointer = new FarPtr(module.ExportedModuleDictionary[Galgsbl.Segment].Invoke(functionOrdinal, true));
                                            break;
                                        case "DOSCALLS":
                                            relocationPointer = new FarPtr(module.ExportedModuleDictionary[Doscalls.Segment].Invoke(functionOrdinal, true));
                                            break;
                                        case "GALME":
                                            relocationPointer = new FarPtr(module.ExportedModuleDictionary[Galme.Segment].Invoke(functionOrdinal, true));
                                            break;
                                        case "PHAPI":
                                            relocationPointer = new FarPtr(module.ExportedModuleDictionary[Phapi.Segment].Invoke(functionOrdinal, true));
                                            break;
                                        case "GALMSG":
                                            relocationPointer = new FarPtr(module.ExportedModuleDictionary[Galmsg.Segment].Invoke(functionOrdinal, true));
                                            break;
                                        case var importedName
                                            when module.ModuleDlls.Any(m =>
                                                m.File.FileName.Split('.')[0].ToUpper() == importedName):
                                            {
                                                //Find the Imported DLL in the List of Required
                                                var importedDll = module.ModuleDlls.First(m =>
                                                    m.File.FileName.Split('.')[0].ToUpper() == importedName);

                                                //Get The Entry Point based on the Ordinal
                                                var initEntryPoint =
                                                    importedDll.File.EntryTable.First(x => x.Ordinal == functionOrdinal);
                                                relocationPointer = new FarPtr((ushort)(initEntryPoint.SegmentNumber + importedDll.SegmentOffset),
                                                    initEntryPoint.Offset);
                                                break;
                                            }
                                        default:
                                            Logger.Error($"({module.ModuleIdentifier}) Unknown or Unimplemented Imported Library: {dll.File.ImportedNameTable[nametableOrdinal].Name}");
                                            continue;
                                    }

                                    //32-Bit Pointer
                                    if (relocationRecord.SourceType == 3)
                                    {
                                        Array.Copy(relocationPointer.Data, 0, s.Data, relocationRecord.Offset, 4);
                                        continue;
                                    }

                                    //16-Bit Values
                                    var result = relocationRecord.SourceType switch
                                    {
                                        //Offset
                                        2 => relocationPointer.Segment,
                                        5 => relocationPointer.Offset,
                                        _ => throw new ArgumentOutOfRangeException(
                                            $"Unhandled Relocation Source Type: {relocationRecord.SourceType}")
                                    };

                                    if (relocationRecord.Flag.HasFlag(EnumRecordsFlag.ImportOrdinalAdditive))
                                        result += BitConverter.ToUInt16(s.Data, relocationRecord.Offset);

                                    Array.Copy(BitConverter.GetBytes(result), 0, s.Data, relocationRecord.Offset, 2);
                                    break;
                                }
                            case EnumRecordsFlag.InternalRef when relocationRecord.SourceType == 3:
                                {
                                    var relocationPointer = new FarPtr(
                                        (ushort)(relocationRecord.TargetTypeValueTuple.Item2 + dll.SegmentOffset),
                                        relocationRecord.TargetTypeValueTuple.Item4);

                                    Array.Copy(relocationPointer.Data, 0, s.Data, relocationRecord.Offset, 4);
                                    break;
                                }
                            case EnumRecordsFlag.InternalRef:
                                {
                                    Array.Copy(
                                        BitConverter.GetBytes(relocationRecord.TargetTypeValueTuple.Item2 +
                                                              dll.SegmentOffset), 0,
                                        s.Data, relocationRecord.Offset, 2);
                                    break;
                                }
                            case EnumRecordsFlag.ImportNameAdditive:
                            case EnumRecordsFlag.ImportName:
                                {
                                    var nametableOrdinal = relocationRecord.TargetTypeValueTuple.Item2;
                                    var functionOrdinal = relocationRecord.TargetTypeValueTuple.Item3;

                                    var newSegment = dll.File.ImportedNameTable[nametableOrdinal].Name switch
                                    {
                                        "MAJORBBS" => Majorbbs.Segment,
                                        "GALGSBL" => Galgsbl.Segment,
                                        "PHAPI" => Phapi.Segment,
                                        "GALME" => Galme.Segment,
                                        "DOSCALLS" => Doscalls.Segment,
                                        _ => throw new Exception(
                                            $"Unknown or Unimplemented Imported Module: {dll.File.ImportedNameTable[nametableOrdinal].Name}")

                                    };

                                    //By-name imports give the offset of the function's name, not an ordinal. PHAPI
                                    //functions are only ever imported by name, so look the name up to get its ordinal
                                    if (newSegment == Phapi.Segment)
                                        functionOrdinal = Phapi.GetOrdinal(dll.File.GetImportedName(functionOrdinal));

                                    var relocationPointer = new FarPtr(newSegment, functionOrdinal);

                                    //32-Bit Pointer
                                    if (relocationRecord.SourceType == 3)
                                    {
                                        Array.Copy(relocationPointer.Data, 0, s.Data, relocationRecord.Offset, 4);
                                        continue;
                                    }

                                    //16-Bit Values
                                    var result = relocationRecord.SourceType switch
                                    {
                                        //Offset
                                        2 => relocationPointer.Segment,
                                        5 => relocationPointer.Offset,
                                        _ => throw new ArgumentOutOfRangeException(
                                            $"Unhandled Relocation Source Type: {relocationRecord.SourceType}")
                                    };

                                    if (relocationRecord.Flag.HasFlag(EnumRecordsFlag.ImportNameAdditive))
                                        result += BitConverter.ToUInt16(s.Data, relocationRecord.Offset);

                                    Array.Copy(BitConverter.GetBytes(result), 0, s.Data, relocationRecord.Offset, 2);
                                    break;

                                }
                            default:
                                throw new Exception("Unsupported Records Flag for Relocation Value");
                        }
                    }
                }
            }
        }

        /// <summary>
        ///     Marks the specified module as "Enabled"
        /// </summary>
        /// <param name="moduleId"></param>
        private void EnableModule(string moduleId)
        {
            _modules[moduleId].ModuleConfig.ModuleEnabled = true;
        }

        /// <summary>
        ///     Disables a Module while the service host is running
        /// </summary>
        /// <param name="moduleId"></param>
        /// <param name="isCrashed"></param>
        private void DisableModule(string moduleId, bool isCrashed = false)
        {
            //Ensure Module is marked Disabled
            _modules[moduleId].ModuleConfig.ModuleEnabled = false;

            //Log Crashed or Disabled
            if (isCrashed)
            {
                Logger.Error($"Module {moduleId} has crashed. Disabling.");
            }
            else
            {
                Logger.Info($"Module {moduleId} has been disabled by /SYSOP command.");
            }

            //Notify Users and Exit Modules
            foreach (var c in _channelDictionary.Values.Where(x => x.CurrentModule?.ModuleIdentifier == moduleId))
            {
                if (isCrashed)
                {
                    c.SendToClient($"|RESET|\r\n|B||RED|The module you were in ({moduleId}) has crashed. Please contact the Sysop and try again later.|RESET|\r\n".EncodeToANSIArray());
                }
                else
                {
                    c.SendToClient($"|RESET|\r\n|B||RED|The module you were in ({moduleId}) has been disabled by the Sysop. Please try again later.|RESET|\r\n".EncodeToANSIArray());
                }

                ExitModule(c);
            }
        }

        /// <summary>
        ///     Returns a new Timer that counts down to the Cleanup Warning prior to the cleanup routine running
        /// </summary>
        /// <returns></returns>
        private Timer SetupCleanupWarningTimer()
        {
            _cleanupWarningMinutesRemaining = CleanupWarningInitialMinutes;

            var initialWarningTime = _cleanupTime + _cleanupGracePeriod - TimeSpan.FromMinutes(CleanupWarningInitialMinutes);
            var dueTime = NowUntil(initialWarningTime);
            var period = TimeSpan.FromMinutes(1);

            return new Timer(SendCleanupWarning, null, (int)dueTime.TotalMilliseconds, (int)period.TotalMilliseconds);
        }

        /// <summary>
        ///     Goes through all the currently active sessions and sends them a warning that the Nightly Cleanup is about to run
        /// </summary>
        /// <param name="_"></param>
        private void SendCleanupWarning(object _)
        {
            if (_cleanupWarningMinutesRemaining > 0)
            {
                Logger.Debug($"in SendCleanupWarning, _cleanupWarningMinutesRemaining = {_cleanupWarningMinutesRemaining}");

                var minuteText = (_cleanupWarningMinutesRemaining > 1) ? "minutes" : "minute";

                foreach (var channel in _channelDictionary.Select(c => c.Value.Channel))
                {
                    Logger.Debug($"Sending cleanup warning to channel {channel}: {_cleanupWarningMinutesRemaining} {minuteText} until shutdown.");
                    _channelDictionary[channel].SendToClient($"|RESET|\r\n|B||MAGENTA|Sorry to interrupt here, but the server will be shutting down in {_cleanupWarningMinutesRemaining} {minuteText} for the nightly \"auto-cleanup\" process. Please finish up and log off... thank you!|RESET|\r\n".EncodeToANSIArray());
                }
                _cleanupWarningMinutesRemaining--;
            }
            else
            {
                _cleanupWarningTimer.Dispose();
                _cleanupWarningTimer = null;
            }
        }

        /// <summary>
        ///     Method Invoked by the Nightly Cleanup time to begin the Nightly Cleanup Process
        /// </summary>
        private void ProcessNightlyCleanup()
        {
            if (_prepareCleanup)
            {
                Logger.Info("Beginning nightly cleanup grace period.");
                _prepareCleanup = false;
                SetCleanupResetModes();
            }

            if (_performCleanup)
            {
                Logger.Info($"Beginning nightly cleanup process.");
                _performCleanup = false;
                DoNightlyCleanup();

                // signal that cleanup has completed
                _cleanupRestartEvent?.Set();
                _cleanupRestartEvent = null;

                _cleanupWarningTimer = SetupCleanupWarningTimer();
                Logger.Info($"Nightly cleanup complete.");
            }
        }

        /// <summary>
        ///     Performs the Nightly Cleanup by invoking "MCUROU" (Nightly Cleanup) and "FINROU" (Finish-Up) routines in each module
        /// </summary>
        private void DoNightlyCleanup()
        {
            Logger.Info("PERFORMING NIGHTLY CLEANUP");

            var localConsoleSessions = _channelDictionary.Values.OfType<LocalConsoleSession>().ToList();

            // Notify Users of Nightly Cleanup
            foreach (var c in _channelDictionary)
                _channelDictionary[c.Value.Channel].SendToClient($"|RESET|\r\n|B||RED|Nightly Cleanup Running -- Please log back on shortly|RESET|\r\n".EncodeToANSIArray());

            // Keep the local console's transport threads alive so it can return to login.
            foreach (var localConsoleSession in localConsoleSessions)
                RemoveSession(localConsoleSession.Channel, false);

            // MajorBBS sets the modes again in hupall() before invoking each module's HUPROU.
            SetCleanupResetModes();

            // removes all sessions before module cleanup
            RemoveSessions(session => true);

            CallModuleRoutine("mcurou", module => Logger.Info($"Calling nightly cleanup routine on module {module.ModuleIdentifier}"));
            CallModuleRoutine("finrou", module => Logger.Info($"Calling finish-up (sys-shutdown) routine on module {module.ModuleIdentifier}"));
            DetachPe32Modules();

            //Save current module config
            var moduleConfigurations = (from m in _modules select m.Value.ModuleConfig).ToList();

            foreach (var module in _modules.Values.ToList())
            {
                var modulePath = module.ModulePath;
                var cleanupCommands = module.Mdf.Cleanup.ToList();
                RemoveModuleArtifacts(module.ModuleIdentifier);

                foreach (var cleanup in cleanupCommands)
                    RunProgram(modulePath, cleanup);
            }

            Logger.Info("NIGHTLY CLEANUP COMPLETE -- RESTARTING HOST");

            Start(moduleConfigurations);

            foreach (var localConsoleSession in localConsoleSessions)
            {
                localConsoleSession.ResetForLogin();
                AddSession(localConsoleSession);
            }
        }

        private void SetCleanupResetModes()
        {
            foreach (var module in _modules.Values)
            {
                if (module.ExportedModuleDictionary.TryGetValue(Majorbbs.Segment, out var exportedModule) &&
                    exportedModule is Majorbbs majorbbs)
                    majorbbs.SetResetModes(Majorbbs.NANSRS);
            }
        }

        /// <summary>
        ///     Returns a TimeSpan representing the time between now and the specified time.
        /// </summary>
        /// <param name="timeOfDay">24-hour timespan representing a time of day, and determining the time between now and the time specified</param>
        /// <returns></returns>
        private TimeSpan NowUntil(TimeSpan timeOfDay)
        {
            var waitTime = timeOfDay - Clock.Now.TimeOfDay;
            if (waitTime < TimeSpan.Zero)
            {
                waitTime += TimeSpan.FromDays(1);
            }

            return waitTime;
        }

        /// <summary>
        ///     Returns an API Report for all currently loaded modules
        ///
        ///     The API Report contains all SDK APIs that are used by the module
        /// </summary>
        public void GenerateAPIReport()
        {
            foreach (var apiReport in _modules.Select(m => new ApiReport(Logger, m.Value)))
            {
                apiReport.GenerateReport();
            }
        }
    }
}
