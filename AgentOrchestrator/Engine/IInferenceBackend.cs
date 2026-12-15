using System.Text.Json.Nodes;

namespace AgentOrchestrator.Engine;

public enum EngineType
{
    Auto,
    LlamaCpp,
    Strata,
}

public sealed record InferenceLaunchRequest(
    string Role,
    string DisplayName,
    string ModelPath,
    string ResolvedModelFile,
    JsonObject AutoLoad,
    int Port,
    int TimeoutSeconds,
    IWorkflowSink Sink);

public sealed record InferenceServerHandle(
    int Pid,
    int Port,
    EngineType Engine,
    string Signature,
    List<string> Args,
    string ModelFile,
    string LogPath);

public interface IInferenceBackend
{
    EngineType Kind { get; }

    bool CanReuse(LlamaServerEntry running, InferenceLaunchRequest request, out bool thinkingOff);

    Task<InferenceServerHandle> StartAsync(InferenceLaunchRequest request, CancellationToken ct = default);

    Task<bool> IsHealthyAsync(int port, CancellationToken ct = default);

    bool Stop(LlamaServerEntry running);
}
