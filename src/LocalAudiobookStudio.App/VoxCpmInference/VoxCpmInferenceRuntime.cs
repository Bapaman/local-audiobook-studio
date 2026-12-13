using LocalAudiobookStudio.App.VoxCpmTraining;
using LocalAudiobookStudio.Application.VoxCpmInference;
using LocalAudiobookStudio.Application.VoxCpmTraining;
using LocalAudiobookStudio.Application.Workers;

namespace LocalAudiobookStudio.App.VoxCpmInference;

internal sealed class VoxCpmInferenceRuntime(VoxCpmTrainingRuntime training, string? workerRoot = null, string? lockPath = null,
    IVoxCpmTrainingMemoryReader? memory = null) : IVoxCpmInferenceRuntime
{
    private readonly IVoxCpmTrainingMemoryReader memoryReader = memory ?? new VoxCpmTrainingMemoryReader();
    internal VoxCpmTrainingRuntime Training { get; } = training;
    internal string WorkerRoot { get; } = workerRoot ?? Path.Combine(AppContext.BaseDirectory,"VoxCpmInferenceWorker");
    private string LockPath { get; } = lockPath ?? Path.Combine(AppContext.BaseDirectory,"locks","voxcpm2-inference.lock.json");
    internal async Task<VoxCpmInferenceRuntimeLease> AcquireAsync(CancellationToken token)
    {
        var scripts = await AcquireScriptsAsync(token); VoxCpmTrainingRuntimeLease? admitted = null;
        try
        {
            admitted = await Training.AcquireAsync(token);
            return new(admitted,scripts);
        }
        catch (OperationCanceledException) { admitted?.Dispose(); scripts.Dispose(); throw; }
        catch { admitted?.Dispose(); scripts.Dispose(); throw new WorkerClientException("worker.runtime.not_ready",true); }
    }
    private async Task<VoxCpmTrainingFilePins> AcquireScriptsAsync(CancellationToken token)
    {
        var scripts = new VoxCpmTrainingFilePins();
        try
        {
            string root = VoxCpmTrainingFilePins.Absolute(WorkerRoot);
            foreach (string other in new[] { Training.Options.WorkerRoot,Training.Options.SourceRoot,Training.Options.ModelRoot,Training.Options.PythonBaseInUse }.Concat(Training.Options.DependencySites))
            {
                string path = VoxCpmTrainingFilePins.Absolute(other);
                if (Within(root,path) || Within(path,root)) throw new WorkerClientException("worker.runtime.not_ready",true);
            }
            await VoxCpmInferenceScripts.PinAsync(scripts,root,LockPath,token);
            return scripts;
        }
        catch (OperationCanceledException) { scripts.Dispose(); throw; }
        catch { scripts.Dispose(); throw new WorkerClientException("worker.runtime.not_ready",true); }
    }
    private static bool Within(string value,string root) => value.Equals(root,StringComparison.OrdinalIgnoreCase) || value.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);

    private void CheckMemory(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { VoxCpmTrainingResourcePolicy.CheckPreflight(memoryReader.AvailableBytes()); }
        catch (VoxCpmTrainingExecutionException error)
        {
            string code = error.Code == "voxcpm_training.memory.insufficient" ? "worker.memory.insufficient" : "worker.runtime.not_ready";
            throw new WorkerClientException(code, true);
        }
    }

    public async Task<RuntimeReadiness> GetReadinessAsync(CancellationToken token=default)
    {
        try
        {
            CheckMemory(token);
            using var scripts = await AcquireScriptsAsync(token);
            var available = await Training.GetReadinessAsync(token);
            if (available.Ready) CheckMemory(token);
            return new(available.Ready,true,available.Ready ? null : "worker.runtime.not_ready",VoxCpmInferenceProfile.Id);
        }
        catch (WorkerClientException e) { return new(false,true,e.Code,VoxCpmInferenceProfile.Id); }
    }
    public async Task<VoxCpmInferenceIdentity> GetIdentityAsync(CancellationToken token)
    {
        try
        {
            CheckMemory(token);
            using var scripts = await AcquireScriptsAsync(token);
            var identity = await Training.GetIdentityAsync(token);
            CheckMemory(token);
            return new(identity, VoxCpmInferenceScripts.ImplementationSha256);
        }
        catch (OperationCanceledException) { throw; }
        catch (WorkerClientException) { throw; }
        catch { throw new WorkerClientException("worker.runtime.not_ready",true); }
    }
}
internal sealed class VoxCpmInferenceRuntimeLease(VoxCpmTrainingRuntimeLease training, VoxCpmTrainingFilePins scripts) : IDisposable
{
    internal VoxCpmTrainingRuntimeLease Training { get; }=training;
    public void Dispose(){try{Training.Dispose();}finally{scripts.Dispose();}}
}
