namespace SharpDeps.Analysis.Roslyn;

/// <summary>
/// Registers the MSBuild instance before any MSBuild type is used.
/// </summary>
/// <remarks>
/// MSBuildLocator must run before the loader touches MSBuild/Workspace types.
/// The registration method is kept in its own type and marked NoInlining so the
/// JIT cannot load Microsoft.Build assemblies earlier than intended.
/// </remarks>
public static class SemanticEnvironment
{
    private static Microsoft.Build.Locator.VisualStudioInstance? registeredInstance;

    internal static string? RegisteredSdkPath => registeredInstance?.MSBuildPath;
    internal static string? RegisteredSdkVersion => registeredInstance?.Version.ToString();

    internal static bool SupportsThreadedBuild => registeredInstance?.Version.Major >= 11;

    /// <summary>
    /// Locates and registers an MSBuild instance. Returns false with a reason when
    /// no usable instance exists; the caller must then report a diagnosable
    /// failure instead of attempting a load.
    /// </summary>
    public static bool TryRegister(string workingDirectory, out string? failureReason)
    {
        return RegisterCore(workingDirectory, out failureReason);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool RegisterCore(string workingDirectory, out string? failureReason)
    {
        failureReason = null;
        try
        {
            if (!Microsoft.Build.Locator.MSBuildLocator.IsRegistered)
            {
                var selected = Microsoft.Build.Locator.MSBuildLocator.QueryVisualStudioInstances(
                    new Microsoft.Build.Locator.VisualStudioInstanceQueryOptions
                    {
                        WorkingDirectory = Path.GetFullPath(workingDirectory),
                        DiscoveryTypes = Microsoft.Build.Locator.DiscoveryType.DotNetSdk
                    }).FirstOrDefault();
                if (selected is null)
                {
                    failureReason =
                        "No MSBuild instance was found. Install the .NET SDK for the target projects "
                        + "(SharpDeps never downloads an SDK automatically).";
                    return false;
                }

                // Locator returns the SDK selected by global.json before newer installations.
                Microsoft.Build.Locator.MSBuildLocator.RegisterInstance(selected);
                registeredInstance = selected;
            }

            return true;
        }
        catch (Exception error)
        {
            failureReason = $"MSBuild registration failed: {error.Message}";
            return false;
        }
    }
}
