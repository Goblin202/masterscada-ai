using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;
using InSAT.Framework.Core.Addins;
using InSAT.Framework.Core.DataModel.Instances;

namespace MasterScadaMcp;

// Loaded by MasterSCADA's AddinManager from bin\Addins. Serves line-delimited JSON over a
// per-user named pipe; every model operation runs on the editor's UI thread.
public sealed class EditorAddin : IMS4DAddin
{
    public const int Protocol = 2;
    const int Listeners = 4;
    const int MaxRequest = 8 * 1024 * 1024, MaxResponse = 32 * 1024 * 1024;

    internal static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    readonly CancellationTokenSource stop = new();
    readonly string token = Guid.NewGuid().ToString("N");
    readonly string pipe = "masterscada-mcp2-" + Environment.ProcessId;
    Dispatcher? dispatcher;
    volatile ProjectInstance? project;
    volatile Ops? ops;
    string? registration;

    public void Init(IServiceProvider serviceProvider)
    {
        dispatcher = Dispatcher.CurrentDispatcher;
        var folder = Environment.GetEnvironmentVariable("MS4_EDITOR_SESSIONS") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MasterSCADA-MCP", "sessions");
        Directory.CreateDirectory(folder);
        registration = Path.Combine(folder, token + ".json");
        Publish();
        for (int i = 0; i < Listeners; i++) _ = Task.Run(AcceptLoop);
        // Roslyn needs ~300 metadata references; load them once, off the UI thread.
        _ = Task.Run(Ops.WarmUpScripting);
    }

    public void InitProject(ProjectInstance projectInstance, IServiceProvider visualServices)
    {
        dispatcher ??= Dispatcher.CurrentDispatcher;
        project = projectInstance;
        ops = new Ops(projectInstance);
        Publish();
    }

    public void CloseProject() { project = null; ops = null; Publish(); }

    public void Close()
    {
        stop.Cancel();
        try { if (registration != null) File.Delete(registration); } catch { }
    }

    void Publish()
    {
        if (registration == null) return;
        var p = project;
        string? location = null;
        try { location = p?.StoreProjectService.Location; } catch { }
        var temp = registration + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new
        {
            protocol = Protocol, token, pipe, pid = Environment.ProcessId,
            projectId = p?.ProjectId, project = p?.Name, location,
            editorVersion = typeof(ProjectInstance).Assembly.GetName().Version?.ToString(),
            addinVersion = typeof(EditorAddin).Assembly.GetName().Version?.ToString(),
        }, Json));
        File.Move(temp, registration, true);
    }

    async Task AcceptLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                // CurrentUserOnly: the OS rejects other Windows users before any byte is read.
                using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stop.Token);
                await Serve(server);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { Trace.WriteLine("MasterScadaMcp: " + e); await Task.Delay(200); }
        }
    }

    // One persistent connection serves many requests; responses carry the request id.
    async Task Serve(NamedPipeServerStream stream)
    {
        var buffer = new byte[65536];
        var line = new MemoryStream();
        while (!stop.IsCancellationRequested && stream.IsConnected)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(), stop.Token);
            if (n == 0) return;
            int start = 0;
            for (int i = 0; i < n; i++)
            {
                if (buffer[i] != (byte)'\n') continue;
                line.Write(buffer, start, i - start);
                start = i + 1;
                var request = line.ToArray();
                line.SetLength(0);
                if (request.Length == 0) continue;
                var response = await Handle(request);
                await stream.WriteAsync(response.AsMemory(), stop.Token);
            }
            line.Write(buffer, start, n - start);
            if (line.Length > MaxRequest) throw new IOException("Request exceeds limit");
        }
    }

    async Task<byte[]> Handle(byte[] raw)
    {
        var watch = Stopwatch.StartNew();
        long id = 0;
        object response;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var r = doc.RootElement.Clone();
            id = r.GetProperty("id").GetInt64();
            if (r.GetProperty("token").GetString() != token) throw new McpError("Неверный токен сессии.");
            string method = r.GetProperty("method").GetString() ?? "";
            var args = r.TryGetProperty("args", out var a) ? a : default;
            string? projectId = r.TryGetProperty("projectId", out var pid) ? pid.GetString() : null;
            // Compilation is CPU-heavy and thread-safe: keep it off the UI thread.
            object? prepared = method == "script" ? Ops.Compile(args) : null;
            var result = await dispatcher!.InvokeAsync(() => Dispatch(method, args, projectId, prepared), DispatcherPriority.Normal, stop.Token);
            response = new { id, ok = true, ms = watch.ElapsedMilliseconds, result };
        }
        catch (Exception e)
        {
            var b = e is System.Reflection.TargetInvocationException t && t.InnerException != null ? t.InnerException : e;
            response = new { id, ok = false, ms = watch.ElapsedMilliseconds, error = b is McpError ? b.Message : b.GetType().Name + ": " + b.Message,
                code = (b as McpError)?.Code };
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(response, Json);
        if (bytes.Length > MaxResponse)
            bytes = JsonSerializer.SerializeToUtf8Bytes(new { id, ok = false, error = "Ответ слишком большой. Уменьшите limit или сузьте выборку." }, Json);
        var output = new byte[bytes.Length + 1];
        bytes.CopyTo(output, 0);
        output[^1] = (byte)'\n';
        return output;
    }

    object Dispatch(string method, JsonElement args, string? projectId, object? prepared)
    {
        var p = project; var o = ops;
        if (method == "status") return Status(p, o);
        if (p == null || o == null || p.Disposing) throw new McpError("В редакторе не открыт проект.", "no-project");
        if (projectId != null && projectId != p.ProjectId)
            throw new McpError($"В редакторе открыт другой проект: {p.Name}.", "project-changed");
        o.PreloadInBackground();
        return o.Execute(method, args, prepared);
    }

    object Status(ProjectInstance? p, Ops? o)
    {
        if (p == null || o == null) return new { protocol = Protocol, project = (string?)null };
        o.PreloadInBackground();
        bool readOnly = false; string? location = null;
        try { location = p.StoreProjectService.Location; readOnly = p.StoreProjectService.OpenedAsReadOnly || p.StoreProjectService.IsProjectReadOnly; } catch { }
        return new
        {
            protocol = Protocol, project = p.Name, projectId = p.ProjectId, location, readOnly,
            items = p.ProjectItemsCount, allItemsLoaded = p.IsAllItemsLoaded,
            canUndo = p.ActionManager.CanUndo, canRedo = p.ActionManager.CanRedo, backup = o.BackupFile,
            bridge = typeof(Ops).Assembly.GetName().Version?.ToString(3), ops = Ops.EditOps,
        };
    }
}

sealed class McpError : Exception
{
    public string? Code { get; }
    public McpError(string message, string? code = null) : base(message) { Code = code; }
}
