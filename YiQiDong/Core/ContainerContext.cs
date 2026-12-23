using Quick.Blazor.Bootstrap.ReverseProxy;
using Quick.Blazor.Bootstrap.ReverseProxy.Model;
using Quick.Fields;
using Quick.Protocol;
using Quick.Protocol.Exceptions;
using Quick.Shell.Utils;
using Quick.Utils;
using System.Buffers;
using System.Diagnostics;
using System.Text;
using YiQiDong.Protocol.V1.Model;
using YiQiDong.Core.Utils;
using YiQiDong.Model;
using YiQiDong.Protocol.V1.QpNotices;
using YiQiDong.Utils;
using LogLevel = YiQiDong.Protocol.V1.Model.LogLevel;

namespace YiQiDong.Core;

public class ContainerContext : IDisposable
{
    public const string EXECUTE_FILE_AGENT = nameof(YiQiDong);

    //日志最多1000行
    public const int MAX_CONSOLE_OUTPUT_LINES = 1000;
    //日志最多50K个字符
    public const int MAX_CONSOLE_OUTPUT_CHARS = 50 * 1024;

    private Timer clearLogFilesTimer;
    private string logFolder;
    private NLog.LogFactory logFactory;
    private NLog.ILogger logger;

    public YqdContainerInfo ContainerInfo { get; private set; }
    public Process Process { get; private set; }
    public QpServerChannel ProcessChannel { get; private set; }
    private List<ReverseProxyRule> reverseProxyRuleList = new List<ReverseProxyRule>();

    //是否显示容器日志
    public bool ShowConsoleHistory { get; set; } = true;
    private int consoleOutputCharCount = 0;
    public Queue<string> ConsoleOutputQueue { get; private set; } = new Queue<string>();
    private CommandExecuterManager commandExecuterManager;
    private NoticeHandlerManager noticeHandlerManager;

    public event EventHandler FunctionListChanged;
    public event EventHandler ConfigFileListChanged;
    public event EventHandler ReverseProxyRuleListChanged;

    private void RaiseEvent_FunctionListChanged()
    {
        FunctionListChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseEvent_ConfigFileListChanged()
    {
        ConfigFileListChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseEvent_ReverseProxyRuleListChanged()
    {
        ReverseProxyRuleListChanged?.Invoke(this, EventArgs.Empty);
    }

    public async ValueTask<YiQiDong.Protocol.V1.QpCommands.Register.Response> Register(QpChannel channel, YiQiDong.Protocol.V1.QpCommands.Register.Request request)
    {
        ProcessChannel = (QpServerChannel)channel;
        channel.Disconnected += Channel_Disconnected;
        pushLog(LogLevel.Info, $"[平台]容器连接成功.");
        return new YiQiDong.Protocol.V1.QpCommands.Register.Response()
        {
            ContainerInfo = ContainerInfo,
            ContainerFolder = ContainerPathUtils.GetContainerFolder(ContainerInfo.Id),
            ImageFolder = ImagePathUtils.GetImageFolder(ContainerInfo.ImageId)
        };
    }

    private async ValueTask<YiQiDong.Protocol.V1.QpCommands.AddReverseProxyRule.Response> AddReverseProxyRule(QpChannel channel, YiQiDong.Protocol.V1.QpCommands.AddReverseProxyRule.Request request)
    {
        if (!request.Path.StartsWith("/"))
            throw new CommandException(255, "Path必须以'/'开头！");
        var path = $"/{ContainerInfo.Id}{request.Path}";
        ReverseProxyManager.Instance.AddRule(path, request.Url);
        lock (reverseProxyRuleList)
        {
            reverseProxyRuleList.Add(new ReverseProxyRule()
            {
                Path = path,
                Url = request.Url,
                Links = request.Links.Select(t => new Quick.Blazor.Bootstrap.ReverseProxy.Model.ReverseProxyRuleLinkInfo()
                {
                    Name = t.Name,
                    Url = t.Url
                }).ToArray()
            });
            ReverseProxyRules = reverseProxyRuleList.ToArray();
        }
        RaiseEvent_ReverseProxyRuleListChanged();
        return new YiQiDong.Protocol.V1.QpCommands.AddReverseProxyRule.Response();
    }

    public string ConsoleHistory
    {
        get
        {
            lock (ConsoleOutputQueue)
                return string.Join(Environment.NewLine, ConsoleOutputQueue);
        }
    }
    public event EventHandler ConsoleHistoryChanged;

    public FunctionInfo[] Functions { get; private set; }
    public string ConfigFileFunctionName { get; private set; }
    public ConfigFileInfo[] ConfigFiles { get; private set; }
    public ReverseProxyRule[] ReverseProxyRules{ get; private set; }

    private bool _IsConnected = false;

    public bool IsConnected
    {
        get { return _IsConnected; }
        private set
        {
            _IsConnected = value;
            ContainerManager.Instance.RaiseEvent_ContainerChanged();
        }
    }

    private void InitLogFactory()
    {
        var config = new NLog.Config.LoggingConfiguration();
        var layout = NLog.Layouts.Layout.FromString("${date:format=HH\\:mm\\:ss.ffff}: ${message}");
        logFolder = Path.Combine(ContainerPathUtils.GetContainerFolder(ContainerInfo.Id), "YiQiDong.Container.Logs");
        var logFile = Path.Combine(logFolder, "${shortdate}.log");
        var fileTarget = new NLog.Targets.FileTarget(string.Empty)
        {
            Layout = layout,
            FileName = logFile
        };
        config.AddRule(NLog.LogLevel.Trace, NLog.LogLevel.Fatal, fileTarget);

        logFactory = new NLog.LogFactory() { Configuration = config };
        logger = logFactory.GetLogger(ContainerInfo.Name);
    }

    public ContainerContext(YqdContainerInfo containerInfo)
    {
        ContainerInfo = containerInfo;

        commandExecuterManager = new CommandExecuterManager();
        commandExecuterManager.Register<YiQiDong.Protocol.V1.QpCommands.Register.Request, YiQiDong.Protocol.V1.QpCommands.Register.Response>(Register);
        commandExecuterManager.Register<YiQiDong.Protocol.V1.QpCommands.AddReverseProxyRule.Request, YiQiDong.Protocol.V1.QpCommands.AddReverseProxyRule.Response>(AddReverseProxyRule);

        noticeHandlerManager = new NoticeHandlerManager();
        noticeHandlerManager.Register<ContainerLogNotice>(handleContainerLogNotice);
        noticeHandlerManager.Register<FunctionListChangedNotice>((_, _) => RefreshFunctionList());
        noticeHandlerManager.Register<ConfigFileListChangedNotice>((_, _) => RefreshConfigFileList());
        noticeHandlerManager.Register<ContainerInitedNotice>(handleContainerInitedNotice);
        noticeHandlerManager.Register<ContainerStartedNotice>(handleContainerStartedNotice);
        noticeHandlerManager.Register<ContainerStopedNotice>(handleContainerStopedNotice);
        noticeHandlerManager.Register<FunctionSessionChangedNotice>(handleFunctionSessionChangedNotice);
        InitLogFactory();
    }

    private void addConsoleHistory(string line)
    {
        line = $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")}: {line}";
        lock (ConsoleOutputQueue)
        {
            while (ConsoleOutputQueue.Count > MAX_CONSOLE_OUTPUT_LINES
                || consoleOutputCharCount > MAX_CONSOLE_OUTPUT_CHARS)
            {
                var delLine = ConsoleOutputQueue.Dequeue();
                consoleOutputCharCount -= delLine.Length;
            }
            ConsoleOutputQueue.Enqueue(line);
            consoleOutputCharCount += line.Length;
        }
        ConsoleHistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void pushLog(LogLevel level, string message)
    {
        addConsoleHistory($"[{level}] {message}");
        //如果启用了记录日志到文件
        if (ContainerInfo.EnableRecordLog)
        {
            try
            {
                switch (level)
                {
                    case LogLevel.Trace:
                        logger.Trace(message);
                        break;
                    case LogLevel.Debug:
                        logger.Debug(message);
                        break;
                    case LogLevel.Info:
                        logger.Info(message);
                        break;
                    case LogLevel.Warn:
                        logger.Warn(message);
                        break;
                    case LogLevel.Error:
                        logger.Error(message);
                        break;
                }
            }
            catch (Exception ex)
            {
                addConsoleHistory("[平台]记录日志到文件时出错，原因：" + ExceptionUtils.GetExceptionMessage(ex));
            }
        }
    }

    //处理容器日志通知
    private async ValueTask handleContainerLogNotice(QpChannel channel, YiQiDong.Protocol.V1.QpNotices.ContainerLogNotice notice)
    {
        pushLog(notice.Level, notice.Content);
    }

    //处理功能列表已改变通知
    private async ValueTask RefreshFunctionList()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var ret = await ProcessChannel?.SendCommand(new YiQiDong.Protocol.V1.QpCommands.GetFunctionList.Request());
                Functions = ret.Items;
            }
            catch (Exception ex)
            {
                pushLog(LogLevel.Warn, $"[平台]刷新容器功能列表时出错，原因：{ExceptionUtils.GetExceptionString(ex)}");
            }
            RaiseEvent_FunctionListChanged();
        });
    }

    private async ValueTask RefreshConfigFileList()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var rep = await ProcessChannel.SendCommand(new YiQiDong.Protocol.V1.QpCommands.GetConfigFileList.Request());
                ConfigFileFunctionName = rep.FunctionName ?? "配置文件";
                ConfigFiles = rep.Items;
            }
            catch (Exception ex)
            {
                pushLog(LogLevel.Warn, $"[平台]刷新配置文件列表时出错，原因：{ExceptionUtils.GetExceptionString(ex)}");
            }
            RaiseEvent_ConfigFileListChanged();
        });
    }

    public async Task<Dictionary<string, string>> GetEnviromentVariables()
    {
        var rep = await ProcessChannel.SendCommand(new YiQiDong.Protocol.V1.QpCommands.GetEnviromentVariables.Request());
        return rep.EnviromentVariables;
    }

    //处理容器初始化完成通知
    private async ValueTask handleContainerInitedNotice(QpChannel channel, ContainerInitedNotice notice)
    {
        Process?.Refresh();
        pushLog(LogLevel.Info, $"[平台]容器启用完成.");
        _ = Task.Run(async () =>
        {
            //刷新容器配置文件
            _ = RefreshConfigFileList();
            //刷新容器功能列表
            _ = RefreshFunctionList();

            //如果设置了自动启动
            if (ContainerInfo.AutoStart)
                await Start();
            IsConnected = true;
            //开始处理定时启动、停止和重启功能
            if (!string.IsNullOrEmpty(ContainerInfo.StartCron))
            {
                startCrontabSchedule = NCrontab.CrontabSchedule.TryParse(ContainerInfo.StartCron);
                if (startCrontabSchedule == null)
                {
                    pushLog(LogLevel.Info, $"[平台]设置的定时启动表示式[{ContainerInfo.StartCron}]无效！");
                }
                else
                {
                    startCronNextExecuteTime = startCrontabSchedule.GetNextOccurrence(DateTime.Now);
                    pushLog(LogLevel.Info, $"[平台]容器已设置定时启动表示式[{ContainerInfo.StartCron}]，下次执行时间：{startCronNextExecuteTime}");
                }
            }
            if (!string.IsNullOrEmpty(ContainerInfo.StopCron))
            {
                stopCrontabSchedule = NCrontab.CrontabSchedule.TryParse(ContainerInfo.StopCron);
                if (stopCrontabSchedule == null)
                {
                    pushLog(LogLevel.Info, $"[平台]设置的定时停止表示式[{ContainerInfo.StopCron}]无效！");
                }
                else
                {
                    stopCronNextExecuteTime = stopCrontabSchedule.GetNextOccurrence(DateTime.Now);
                    pushLog(LogLevel.Info, $"[平台]容器已设置定时停止表示式[{ContainerInfo.StopCron}]，下次执行时间：{stopCronNextExecuteTime}");
                }
            }
            if (!string.IsNullOrEmpty(ContainerInfo.RestartCron))
            {
                restartCrontabSchedule = NCrontab.CrontabSchedule.TryParse(ContainerInfo.RestartCron);
                if (restartCrontabSchedule == null)
                {
                    pushLog(LogLevel.Info, $"[平台]设置的定时重启表示式[{ContainerInfo.RestartCron}]无效！");
                }
                else
                {
                    restartCronNextExecuteTime = restartCrontabSchedule.GetNextOccurrence(DateTime.Now);
                    pushLog(LogLevel.Info, $"[平台]容器已设置定时重启表示式[{ContainerInfo.RestartCron}]，下次执行时间：{restartCronNextExecuteTime}");
                }
            }

            if (startCrontabSchedule != null
                || stopCrontabSchedule != null
                || restartCrontabSchedule != null)
            {
                ctsCron?.Cancel();
                ctsCron = new CancellationTokenSource();
                _ = beginCheckCron(ctsCron.Token);
            }
        });
    }

    private async ValueTask handleContainerStartedNotice(QpChannel channel, ContainerStartedNotice notice)
    {
        pushLog(LogLevel.Info, "[平台]容器启动完成.");
    }

    private async ValueTask handleContainerStopedNotice(QpChannel channel, ContainerStopedNotice notice)
    {
        pushLog(LogLevel.Info, "[平台]容器停止完成.");
    }

    private Dictionary<string, Action<FunctionSessionChangedNotice>> functionSessionChangedNoticeHandlerDict = new();

    public void AddFunctionSessionChangedNoticeHandler(string sessionId, Action<FunctionSessionChangedNotice> handler)
    {
        lock (functionSessionChangedNoticeHandlerDict)
            functionSessionChangedNoticeHandlerDict[sessionId] = handler;
    }

    public void RemoveFunctionSessionChangedNoticeHandler(string sessionId)
    {
        lock (functionSessionChangedNoticeHandlerDict)
            if (functionSessionChangedNoticeHandlerDict.ContainsKey(sessionId))
                functionSessionChangedNoticeHandlerDict.Remove(sessionId);
    }

    private async ValueTask handleFunctionSessionChangedNotice(QpChannel channel, FunctionSessionChangedNotice notice)
    {
        if (functionSessionChangedNoticeHandlerDict.TryGetValue(notice.SessionId, out var handler))
            handler.Invoke(notice);
    }

    public void BeginEnable()
    {
        if (!ContainerInfo.Enable)
            return;
        var containerInfo = ContainerInfo;
        if (containerInfo == null)
            return;

        if (Process != null)
            return;

        QpServer containerServer = null;
        var imageInfo = containerInfo.Image;
        if (imageInfo == null)
        {
            pushLog(LogLevel.Error, $"容器关联的镜像[{containerInfo.ImageId}]不存在！");
            return;
        }
        var imageFolder = ImagePathUtils.GetImageFolder(imageInfo.Id);
        var containerFolder = ContainerPathUtils.GetContainerFolder(containerInfo.Id);
        RuntimeInfo[] runtimes = null;
        if (ContainerInfo.RuntimeIds != null && ContainerInfo.RuntimeIds.Length > 0)
        {
            List<RuntimeInfo> runtimeList = new List<RuntimeInfo>();
            foreach (var runtimeId in ContainerInfo.RuntimeIds)
            {
                var runtimeInfo = RuntimeManager.Instance.Get(runtimeId);
                if (runtimeInfo == null)
                {
                    pushLog(LogLevel.Warn, $"[平台]未找到编号为[{runtimeId}]的运行库。");
                    continue;
                }
                runtimeList.Add(runtimeInfo);
            }
            runtimes = runtimeList.ToArray();
        }
        if (imageInfo.Runtime != null && imageInfo.Runtime.Length > 0)
        {
            if (runtimes == null)
            {
                pushLog(LogLevel.Error, $"[平台]容器未配置镜像要求的运行库[{string.Join(",", imageInfo.Runtime)}]");
                return;
            }
            foreach (var line in imageInfo.Runtime)
            {
                var nameAndVersion = NameAndVersion.Parse(line);
                var runtime = runtimes.FirstOrDefault(t => t.Name == nameAndVersion.Name);
                if (runtime == null)
                {
                    pushLog(LogLevel.Error, $"[平台]容器未配置镜像要求的运行库[{line}]");
                    return;
                }
                var containerRuntimeVersion = Version.Parse(runtime.Version);
                var imageRuntimeVersionString = nameAndVersion.Version;
                if (!imageRuntimeVersionString.Contains("."))
                    imageRuntimeVersionString += ".0";
                var imageRuntimeVersion = Version.Parse(imageRuntimeVersionString);
                if (containerRuntimeVersion < imageRuntimeVersion)
                {
                    pushLog(LogLevel.Error, $"[平台]容器配置运行库[{nameAndVersion.Name}]的版本[{runtime.Version}]小于镜像中要求的运行库版本[{nameAndVersion.Version}]");
                    return;
                }
            }
        }
        while (true)
        {
            var cpuUsedPercent = Program.SystemInfoContext.CpuInfo.UsedPercent;
            if (cpuUsedPercent > 90)
            {
                pushLog(LogLevel.Info, $"[平台]当前CPU使用率[{cpuUsedPercent}%]较高,{Program.Config.AgentInitInterval}毫秒后再试.");
                Thread.Sleep(Program.Config.AgentInitInterval);
                continue;
            }
            break;
        }
        pushLog(LogLevel.Info, "[平台]正在启用容器...");
        var psi = new ProcessStartInfo() { WorkingDirectory = imageFolder };
        //如果没有AgentExecute，则由YiQiDong启动加载
        if (string.IsNullOrEmpty(imageInfo.AgentExecute))
        {
#if DEBUG
            psi.FileName = "dotnet";
            var executeFileAgentDir = Path.GetFullPath(FolderUtils.GetPathUnderProgramDir("../../../YiQiDong/bin/Debug"));
            psi.ArgumentList.Add(Path.Combine(executeFileAgentDir, $"{EXECUTE_FILE_AGENT}.dll"));
#else
            var executeFileName = EXECUTE_FILE_AGENT;
            if (OperatingSystem.IsWindows())
                executeFileName += ".exe";
            psi.FileName = executeFileName;
#endif
        }
        //否则运行指定的AgentExecute
        else
        {
            var processFileName = imageInfo.AgentExecute;
            var tmpFileName = Path.Combine(imageFolder, processFileName);
            if (File.Exists(tmpFileName))
            {
                processFileName = tmpFileName;
                //如果是在非Windows上运行，则检查添加文件可执行权限
                if (!OperatingSystem.IsWindows())
                    Utils.Unix.UnixUtils.AddExecutePermissionToFile(processFileName);
            }
            psi.FileName = processFileName;
        }
        if (!string.IsNullOrEmpty(imageInfo.AgentStartup))
            psi.ArgumentList.Add(imageInfo.AgentStartup);
        psi.ArgumentList.Add(containerInfo.Name);
        try
        {
            var pipeName = $"{nameof(YiQiDong)}.ContainerInterface.{ContainerInfo.Id}.{DateTime.Now.Ticks}";
            var interfaceUrl = $"{Quick.Protocol.Pipeline.QpPipelineClientOptions.URI_SCHEMA}://./{pipeName}?TransportTimeout={containerInfo.TransportTimeout}";
            if (containerInfo.EnableCompress)
                interfaceUrl += $"&{nameof(containerInfo.EnableCompress)}={containerInfo.EnableCompress}";
            if (containerInfo.EnableEncrypt)
            {
                interfaceUrl += $"&{nameof(containerInfo.EnableEncrypt)}={containerInfo.EnableEncrypt}";
                interfaceUrl += $"&{nameof(containerInfo.EncryptAlgorithm)}={containerInfo.EncryptAlgorithm}";
                interfaceUrl += $"&{nameof(containerInfo.EncryptMode)}={containerInfo.EncryptMode}";
                interfaceUrl += $"&{nameof(containerInfo.EncryptPadding)}={containerInfo.EncryptPadding}";
            }
            var options = new Quick.Protocol.Pipeline.QpPipelineServerOptions()
            {
                PipeName = pipeName,
                MaxNumberOfServerInstances = 1,
                Password = nameof(YiQiDong),
                ServerProgram = "易启动容器接口管理器",
                InstructionSet = [YiQiDong.Protocol.V1.Instruction.Instance]
            };
            options.RegisterCommandExecuterManager(commandExecuterManager);
            options.RegisterNoticeHandlerManager(noticeHandlerManager);
            options.ProtocolErrorHandler = Process_OnProtocolError;
            containerServer = options.CreateServer();
            containerServer.Start();

            pushLog(LogLevel.Info, "[平台]容器进程文件名：" + psi.FileName);
            pushLog(LogLevel.Info, "[平台]容器进程参数：" + string.Join(" ", psi.ArgumentList));
            //添加镜像目录、容器目录环境变量
            psi.Environment[Consts.IMAGE_DIR] = imageFolder;
            psi.Environment[Consts.CONTAINER_DIR] = containerFolder;
            psi.Environment[Consts.CONTAINER_INTERFACE_URL] = interfaceUrl;

            //添加运行库的其他环境变量
            foreach (var item in RuntimeManager.Instance.GetRuntimesEnvironment(runtimes))
                psi.Environment[item.Key] = item.Value;
            //添加镜像的其他环境变量
            foreach (var item in ImageManager.Instance.GetImageEnvironment(imageInfo))
                psi.Environment[item.Key] = item.Value;
            //添加容器配置的环境变量
            foreach (var item in ContainerInfo.GetEnvironmentVariables())
                psi.Environment[item.Key] = item.Value;

            //添加PATH路径
            var pathList = new List<string>();
            pathList.AddRange(ImageManager.Instance.GetImagePath(imageInfo));
            pathList.AddRange(RuntimeManager.Instance.GetRuntimesPath(runtimes));

            //启动进程
            var process = RuntimeUtils.StartProcess(psi, pathList);
            process.EnableRaisingEvents = true;
            process.ErrorDataReceived += Process_ErrorDataReceived;
            process.BeginErrorReadLine();
            process.OutputDataReceived += Process_OutputDataReceived;
            process.BeginOutputReadLine();

            pushLog(LogLevel.Info, $"[平台]容器进程[PID:{process?.Id}]已创建");
            Process = process;
            process.WaitForExitAsync().ContinueWith(task =>
            {
                containerServer?.Dispose();
                pushLog(LogLevel.Info, $"[平台]容器进程[PID:{process.Id}]已退出，退出码：{process.ExitCode}");
                if (ContainerInfo.Enable)
                    _ = afterContainerDisconnected();
            });
        }
        catch (Exception ex)
        {
            containerServer?.Dispose();
            pushLog(LogLevel.Error, $"[平台]启动容器进程失败，文件：{psi.FileName}，参数：{psi.Arguments}，原因：{ExceptionUtils.GetExceptionMessage(ex)}...");
        }
    }

    private void Process_ErrorDataReceived(object sender, DataReceivedEventArgs e)
    {
        pushLog(LogLevel.Error, e.Data);
    }

    private void Process_OutputDataReceived(object sender, DataReceivedEventArgs e)
    {
        pushLog(LogLevel.Info, e.Data);
    }    

    private void Process_OnProtocolError(Stream stream, ReadOnlySequence<byte> bytes)
    {
        var isFirstLine = true;
        var encoding = Encoding.UTF8;
        using (var reader = new StreamReader(stream, encoding))
        {
            var line = reader.ReadLine();
            if (isFirstLine)
            {
                line = encoding.GetString(bytes) + line;
                isFirstLine = false;
            }
            pushLog(LogLevel.Error, line);
        }
        pushLog(LogLevel.Error, $"[平台]容器进程输出数据格式错误，正在退出进程。。。");
        try
        {
            Process?.Kill(true);
        }
        catch { }
    }

    public void BeginDisable()
    {
        pushLog(LogLevel.Info, "[平台]正在禁用容器...");
        ctsCron?.Cancel();
        if (ProcessChannel != null)
        {
            ProcessChannel.Disconnected -= Channel_Disconnected;
            try
            {
                //先尝试发送退出指令。最多等待1秒
                ProcessChannel.SendCommand(
                    new YiQiDong.Protocol.V1.QpCommands.Exit.Request(), 1000).Wait();

                //如果发送退出指令成功，则等待进程退出。最多等待10秒
                if (Process != null)
                {
                    Process.WaitForExit(10 * 1000);
                    if (Process.HasExited)
                        Process = null;
                }
            }
            catch (Exception ex)
            {
                pushLog(LogLevel.Info, "[平台]向容器发送退出指令出错。原因：" + ExceptionUtils.GetExceptionMessage(ex));
            }
            ProcessChannel?.Dispose();
            ProcessChannel = null;
        }

        IsConnected = false;
        //如果发了退出指令后，进程还没有退出。则强制结束进程
        if (Process != null)
        {
            try
            {
                Process.Kill(true);
            }
            catch (Exception ex)
            {
                pushLog(LogLevel.Info, "[平台]禁用结束进程时出错，原因：" + ExceptionUtils.GetExceptionString(ex));
            }
            Process = null;
            ProcessChannel = null;
        }
        pushLog(LogLevel.Info, "[平台]容器禁用完成.");
    }

    private async Task afterContainerDisconnected()
    {
        IsConnected = false;

        await Task.Delay(TimeSpan.FromSeconds(ContainerInfo.StartRetryIntervalSeconds));
        var process = Process;
        var processChannel = ProcessChannel;

        if (process == null)
            return;

        Process = null;
        ProcessChannel = null;
        
        //清空代理规则
        try
        {
            lock (reverseProxyRuleList)
                reverseProxyRuleList.Clear();
            RaiseEvent_ReverseProxyRuleListChanged();
            ReverseProxyManager.Instance.RemoveRules($"/{ContainerInfo.Id}/");
        }
        catch (Exception ex)
        {
            pushLog(LogLevel.Error, $"清空代理规则时出错，原因：{ExceptionUtils.GetExceptionString(ex)}");
        }
        try
        {
            //停止连接通道
            if (processChannel != null)
            {
                processChannel.Disconnected -= Channel_Disconnected;
                processChannel.Dispose();
            }
        }
        catch (Exception ex)
        {
            pushLog(LogLevel.Error, $"停止连接通道时出错，原因：{ExceptionUtils.GetExceptionString(ex)}");
        }
        try
        {
            //杀死进程
            if (process != null && !process.HasExited)
            {
                pushLog(LogLevel.Info, $"[平台]正在向进程[PID:{process?.Id}]发送退出命令。。。");
                process.Kill(true);
                pushLog(LogLevel.Info, $"向进程[PID:{process?.Id}]发送退出命令完成。");
                while (!process.HasExited)
                {
                    await Task.Delay(10 * 1000);
                    if (process.HasExited)
                        break;
                    pushLog(LogLevel.Info, $"向进程[PID:{process?.Id}]发送退出命令后，进程仍未退出！");
                }
            }
        }
        catch (Exception ex)
        {
            pushLog(LogLevel.Error, $"向进程[PID:{process?.Id}]发送退出命令出错，原因：{ExceptionUtils.GetExceptionString(ex)}");
        }

        if (ContainerInfo.Enable)
        {
            await Task.Delay(5000);
            if (Process == null)
                BeginEnable();
        }
    }

    private void Channel_Disconnected(object sender, EventArgs e)
    {
        pushLog(LogLevel.Info, $"[平台][PID:{Process?.Id}]到容器的连接已经断开，原因：{ExceptionUtils.GetExceptionString(ProcessChannel?.LastException)}");
        _ = afterContainerDisconnected();
    }

    private CancellationTokenSource ctsCron;
    private DateTime startCronNextExecuteTime;
    private DateTime stopCronNextExecuteTime;
    private DateTime restartCronNextExecuteTime;
    private NCrontab.CrontabSchedule startCrontabSchedule;
    private NCrontab.CrontabSchedule stopCrontabSchedule;
    private NCrontab.CrontabSchedule restartCrontabSchedule;

    public void Enable()
    {
        ContainerInfo.Enable = true;
        ContainerManager.Instance.SaveContainerFile(ContainerInfo);
        ContainerManager.Instance.RaiseEvent_ContainerChanged();
        BeginEnable();
    }

    public void Disable()
    {
        ContainerInfo.Enable = false;
        BeginDisable();
        ContainerManager.Instance.SaveContainerFile(ContainerInfo);
        ContainerManager.Instance.RaiseEvent_ContainerChanged();
    }

    private async Task beginCheckLog(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                //每天检查一次日志文件是否需要删除
                await Task.Delay(TimeSpan.FromDays(1), cancellationToken);
                checkDeleteLogFiles();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task beginCheckCron(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            checkCron();
        }
    }

    private void checkCron()
    {
        var currentTime = DateTime.Now;
        if (startCrontabSchedule != null && currentTime >= startCronNextExecuteTime)
        {
            pushLog(LogLevel.Info, "[平台]到达设置的自动启动时间，开始启动容器...");
            try { Start(); }
            catch { }
            startCronNextExecuteTime = startCrontabSchedule.GetNextOccurrence(currentTime);
        }
        if (stopCrontabSchedule != null && currentTime >= stopCronNextExecuteTime)
        {
            pushLog(LogLevel.Info, "[平台]到达设置的自动停止时间，开始停止容器...");
            try { Stop().Wait(); }
            catch { }
            stopCronNextExecuteTime = stopCrontabSchedule.GetNextOccurrence(currentTime);
        }
        if (restartCrontabSchedule != null && currentTime >= restartCronNextExecuteTime)
        {
            pushLog(LogLevel.Info, "[平台]到达设置的自动重启时间，开始重启容器...");
            try { Restart().Wait(); }
            catch { }
            restartCronNextExecuteTime = restartCrontabSchedule.GetNextOccurrence(currentTime);
        }
    }

    private CancellationTokenSource startCts;

    public Task Start()
    {
        if (ProcessChannel == null)
            return null;
        startCts?.Cancel();
        startCts = new CancellationTokenSource();

        ContainerInfo.AutoStart = true;
        lock (reverseProxyRuleList)
            reverseProxyRuleList.Clear();
        RaiseEvent_ReverseProxyRuleListChanged();
        ReverseProxyManager.Instance.RemoveRules($"/{ContainerInfo.Id}/");
        ContainerManager.Instance.SaveContainerFile(ContainerInfo);
        ContainerManager.Instance.RaiseEvent_ContainerChanged();

        //如果有启动脚本，则先执行
        if (!string.IsNullOrEmpty(ContainerInfo.StartScript))
        {
            pushLog(LogLevel.Info, "开始执行启动脚本...");
            executeScripts(ContainerInfo.StartScript);
        }
        //开始检查日志文件
        if (ContainerInfo.EnableRecordLog && ContainerInfo.LogSaveDays > 0)
            _ = beginCheckLog(startCts.Token);

        return ProcessChannel.SendCommand(
            new YiQiDong.Protocol.V1.QpCommands.Start.Request()).ContinueWith(t =>
        {
            if (t.IsFaulted)
                pushLog(LogLevel.Error, "[平台]发送启动指令出错，原因：" + ExceptionUtils.GetExceptionString(t.Exception.InnerException));
            else
                pushLog(LogLevel.Info, "[平台]发送启动指令成功.");
        });
    }
    private void executeScripts(string scripts)
    {
        var lines = scripts.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            try
            {
                var ret = ProcessUtils.ExecuteShell(line);
                if (!string.IsNullOrEmpty(ret.Output))
                    pushLog(LogLevel.Info, ret.Output);
                if (!string.IsNullOrEmpty(ret.Error))
                    pushLog(LogLevel.Error, ret.Error);
            }
            catch (Exception ex)
            {
                pushLog(LogLevel.Error, $"执行脚本[{line}]时出错，原因：{ExceptionUtils.GetExceptionMessage(ex)}");
            }
        }
    }

    public async Task Stop(bool saveContainerInfoFile = true)
    {
        startCts?.Cancel();
        startCts = null;

        if (ProcessChannel == null)
            return;

        ContainerInfo.AutoStart = false;
        lock (reverseProxyRuleList)
            reverseProxyRuleList.Clear();
        RaiseEvent_ReverseProxyRuleListChanged();
        ReverseProxyManager.Instance.RemoveRules($"/{ContainerInfo.Id}/");
        if (saveContainerInfoFile)
            ContainerManager.Instance.SaveContainerFile(ContainerInfo);
        ContainerManager.Instance.RaiseEvent_ContainerChanged();
        var isAutoInitBeforeSendCommand = ContainerInfo.Enable;
        try
        {
            await ProcessChannel.SendCommand
                (new YiQiDong.Protocol.V1.QpCommands.Stop.Request()).ConfigureAwait(false);
            pushLog(LogLevel.Info, "[平台]发送停止指令成功.");
        }
        catch (Exception ex)
        {
            pushLog(LogLevel.Error, "[平台]发送停止指令出错，原因：" + ExceptionUtils.GetExceptionString(ex));
        }
        //如果有停止脚本，则执行
        if (!string.IsNullOrEmpty(ContainerInfo.StopScript))
        {
            pushLog(LogLevel.Info, "开始执行停止脚本...");
            executeScripts(ContainerInfo.StopScript);
        }
    }

    public async Task Restart()
    {
        await Stop();
        await Task.Delay(1000);
        await Start();
    }

    public void ClearContainerHistory()
    {
        lock (ConsoleOutputQueue)
        {
            ConsoleOutputQueue.Clear();
            consoleOutputCharCount = 0;
        }
        ConsoleHistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    public string OpenFunctionSession(FunctionInfo function)
    {
        var ret = ProcessChannel?.SendCommand(
            new YiQiDong.Protocol.V1.QpCommands.OpenFunctionSession.Request() { FunctionId = function.Id }, function.ExecuteTimeout).Result;
        return ret?.SessionId;
    }

    public void CloseFunctionSession(FunctionInfo function, string sessionId)
    {
        _ = ProcessChannel?.SendCommand(
            new YiQiDong.Protocol.V1.QpCommands.CloseFunctionSession.Request() { SessionId = sessionId }, function.ExecuteTimeout).Result;
    }

    public List<FieldForGet> ExecuteFunction(FunctionInfo function, string[] fieldIds = null, List<FieldForPost> fields = null, string sessionId = null)
    {
        var request = new FunctionRequest()
        {
            FunctionId = function.Id,
            FieldIds = fieldIds,
            Fields = fields,
            SessionId = sessionId
        };
        var ret = ProcessChannel?.SendCommand(
            new YiQiDong.Protocol.V1.QpCommands.ExecuteFunction.Request() { Data = request }, function.ExecuteTimeout).Result;
        return ret?.Items;
    }

    //检查删除日志文件
    private void checkDeleteLogFiles()
    {
        var dir = logFolder;
        var logSaveDays = ContainerInfo.LogSaveDays;
        //如果日志目录不存在，则跳过此次检查
        if (!Directory.Exists(dir))
            return;
        var files = Directory.GetFiles(dir, "*.log");
        //如果日志文件的数量小于等于设置的保存天数，则跳过此次检查
        if (files.Length <= logSaveDays)
            return;

        var toDelFiles = files.OrderBy(t => t).Take(files.Length - logSaveDays).ToArray();
        foreach (var file in toDelFiles)
        {
            try
            {
                File.Delete(file);
                pushLog(LogLevel.Info, $"[平台]删除日志文件[{file}]成功");
            }
            catch (Exception ex)
            {
                pushLog(LogLevel.Error, $"[平台]删除日志文件[{file}]失败，原因：{ExceptionUtils.GetExceptionMessage(ex)}");
            }
        }
    }

    public void Dispose()
    {
        clearLogFilesTimer?.Dispose();
        clearLogFilesTimer = null;
        logger = null;
        logFactory?.Dispose();
        logFactory = null;
    }
}
