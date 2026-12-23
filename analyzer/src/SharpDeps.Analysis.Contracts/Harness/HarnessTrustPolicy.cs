namespace SharpDeps.Analysis.Contracts.Harness;

public enum HarnessOperation { ReadSaved, Index, Update, Watch, Restore, WriteStore }

public static class HarnessTrustPolicy
{
    public static bool Allows(HarnessOperation operation, bool isTrusted)
        => Enum.IsDefined(operation) && (operation == HarnessOperation.ReadSaved || isTrusted);
}
