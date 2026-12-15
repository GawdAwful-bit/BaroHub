namespace BaroHub.GameIntegration;

public sealed record WorkerWorldCheckpoint(long Revision, long Shift, string SavePath);

public static class NativeWorkerBootstrap
{
    public static WorkerWorldCheckpoint StageWorld(string masterStatePath, string checkpointDirectory, string workerSavePath)
        => StageWorld(LocalWorkerLink.ReadWorld(masterStatePath), checkpointDirectory, workerSavePath);

    public static WorkerWorldCheckpoint StageWorld(Campaign state, string checkpointDirectory, string workerSavePath)
    {
        // The master can atomically publish the next revision while this exact one is being copied.
        var name = state.NativeCheckpoint ?? throw new InvalidDataException("The master has no native checkpoint.");
        var source = NativeWorldSimulation.ResolveCheckpoint(checkpointDirectory, name);
        File.Copy(source, workerSavePath);
        return new WorkerWorldCheckpoint(state.WorldRevision, state.Shift, workerSavePath);
    }

    public static void StageRoundRecovery(string savedRound, string stagedSave)
    {
        File.Copy(Path.ChangeExtension(savedRound, null) + "_CharacterData.xml",
            Path.ChangeExtension(stagedSave, null) + "_CharacterData.xml", overwrite: true);
        File.Copy(savedRound, stagedSave, overwrite: true);
    }
}
