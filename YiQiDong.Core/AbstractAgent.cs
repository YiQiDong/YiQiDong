using Quick.Fields;
using Quick.Utils;
using YiQiDong.Agent;
using YiQiDong.Protocol.V1.Model;

namespace YiQiDong.Core;

public abstract class AbstractAgent : IAgent
{
    public const string DEFAULT_PROCESS_NAME = "YiQiDong:Agent";
    private Dictionary<string, AbstractFunction> functionDict = new Dictionary<string, AbstractFunction>();
    private Dictionary<string, AbstractSessionFunction> sessionFunctionDict = new Dictionary<string, AbstractSessionFunction>();

    public virtual string ProcessName => DEFAULT_PROCESS_NAME;
    public virtual string ConfigFilesFunctionName { get; }
    public virtual ConfigFileInfo[] GetConfigFiles() => null;
    private CancellationTokenSource cts;
    protected CancellationToken AgentStartCancellationToken { get; private set; }

    public virtual void Init()
    {
        functionDict.Clear();
    }

    protected void AddFunction(AbstractFunction function)
    {
        functionDict[function.Id] = function;
    }

    void IAgent.Start()
    {
        cts?.Cancel();
        cts = new CancellationTokenSource();
        var cancellationToken = AgentStartCancellationToken = cts.Token;

        AgentContext.RaiseEvent_FunctionListChanged();
        try
        {
            Start();
        }
        catch (Exception ex)
        {
            AgentContext.LogError($"启动容器时出错，原因：{ExceptionUtils.GetExceptionMessage(ex)}");
            AgentContext.LogDebug(ExceptionUtils.GetExceptionString(ex));
            try { Stop(); } catch { }
            if (!AgentContext.IsContainerRuning || AgentContext.Container.StartRetryIntervalSeconds <= 0)
                throw;
            Task.Run(async () =>
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    AgentContext.LogInfo($"将在{AgentContext.Container.StartRetryIntervalSeconds}秒后再次尝试启动...");
                    await Task.Delay(TimeSpan.FromSeconds(AgentContext.Container.StartRetryIntervalSeconds), cancellationToken);
                    try
                    {
                        Start();
                        if (cancellationToken.IsCancellationRequested)
                            Stop();
                        break;
                    }
                    catch (Exception ex)
                    {
                        try { Stop(); } catch { }
                        AgentContext.LogError($"启动容器时出错，原因：{ExceptionUtils.GetExceptionMessage(ex)}");
                        AgentContext.LogDebug(ExceptionUtils.GetExceptionString(ex));
                    }
                }
            });
        }
    }

    void IAgent.Stop()
    {
        try
        {
            Stop();
        }
        catch (Exception ex)
        {
            AgentContext.LogError($"停止容器时出错，原因：{ExceptionUtils.GetExceptionMessage(ex)}");
            AgentContext.LogDebug(ExceptionUtils.GetExceptionString(ex));
        }
        cts?.Cancel();
        cts = null;
        AgentContext.RaiseEvent_FunctionListChanged();
        AbstractSessionFunction[] sessionFunctions = null;
        lock (sessionFunctionDict)
        {
            sessionFunctions = sessionFunctionDict.Values.ToArray();
            sessionFunctionDict.Clear();
        }
        foreach (var function in sessionFunctions)
            function.Stop();        
    }



    protected virtual void Start() { }

    protected virtual void Stop() { }

    public virtual FunctionInfo[] GetFunctionList()
    {
        return functionDict.Values.Where(t => t.IsVisiable()).Select(t => t.Info).ToArray();
    }

    private AbstractFunction GetFunction(string functionId)
    {
        if (string.IsNullOrEmpty(functionId))
            throw new ArgumentNullException(nameof(functionId));

        if (!functionDict.TryGetValue(functionId, out var function))
            throw new ApplicationException($"未找到编号为[{functionId}]的功能。");
        return function;
    }

    private AbstractSessionFunction GetSessionFunction(string functionId)
    {
        var session = GetFunction(functionId) as AbstractSessionFunction;
        if (session == null)
            throw new ApplicationException($"未找到编号为[{functionId}]的功能。");
        return session;
    }

    public virtual List<FieldForGet> ExecuteFunction(FunctionRequest request)
    {
        AbstractFunction function = null;
        if (string.IsNullOrEmpty(request.SessionId))
            function = GetFunction(request.FunctionId);
        else
            lock (sessionFunctionDict)
            {
                if (!sessionFunctionDict.TryGetValue(request.SessionId, out var tmpFunction))
                    throw new ApplicationException($"未找到SessionId编号为[{request.SessionId}]的功能。");
                function = tmpFunction;
            }
        try
        {
            if (request.FieldIds == null || request.Fields == null)
                request = null;
            return function.Execute(request);
        }
        catch (Exception ex)
        {
            return
            [
                new FieldForGet(){ Name="错误",Description=ExceptionUtils.GetExceptionString(ex), Type = FieldType.Alert }
            ];
        }
    }

    public string OpenFunctionSession(Quick.Protocol.QpChannel channel, string functionId)
    {
        var function = GetSessionFunction(functionId);
        var sessionId = Guid.NewGuid().ToString("N");
        var functionInstance = function.Create(sessionId, channel);

        lock (sessionFunctionDict)
            sessionFunctionDict[sessionId] = functionInstance;

        Task.Delay(100).ContinueWith(t => functionInstance.Start());
        return sessionId;
    }

    public void CloseFunctionSession(string sessionId)
    {
        AbstractSessionFunction functionInstance;
        lock (sessionFunctionDict)
        {
            if (!sessionFunctionDict.TryGetValue(sessionId, out functionInstance))
                return;
            sessionFunctionDict.Remove(sessionId);
        }
        functionInstance.Stop();
    }
}
