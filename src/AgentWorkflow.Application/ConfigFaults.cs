using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Application;

/// <summary>
/// The faults and warnings a call returns for bad configuration. Messages hold setting keys, paths and versions. No builder takes a configured
/// value; <c>problem</c>, <c>defaultUsed</c> and a load failure's message are caller text that must not hold a value.
/// </summary>
public static class ConfigFaults
{
    /// <summary>A setting, workflow or store the call needs is unusable.</summary>
    public const string Code = "config-invalid";

    /// <summary>A renamed setting or definition name was used (still read, or no longer read with a default in its place).</summary>
    public const string Renamed = "renamed";

    /// <summary>A setting was unusable and its default is in effect.</summary>
    public const string Fallback = "setting-fallback";

    /// <summary>
    /// The workflow definition failed to load; <paramref name="loadFailure"/> is the loader's refusal. Its message is appended verbatim, so
    /// loader messages must never echo a configured value.
    /// </summary>
    public static Violation Definition(Violation loadFailure, string workflowId, string path, PackageVersion running)
    {
        ArgumentNullException.ThrowIfNull(loadFailure);
        ArgumentNullException.ThrowIfNull(running);
        var message = $"Workflow '{workflowId}' ({path}) did not load: {loadFailure.Message} [{loadFailure.Code}] Running {running}; a newer package may be needed.";
        var fault = new Violation(Code, message, path);
        return fault;
    }

    /// <summary>A setting the call depends on has a problem; <paramref name="problem"/> names what is wrong, not the value.</summary>
    public static Violation Setting(string key, string problem, PackageVersion running)
    {
        ArgumentNullException.ThrowIfNull(running);
        var fault = new Violation(Code, $"{key}: {problem} Running {running}.", key);
        return fault;
    }

    /// <summary>A setting was unusable and <paramref name="defaultUsed"/> is in effect.</summary>
    public static Violation FallbackWarning(string key, string problem, string defaultUsed)
    {
        var warning = new Violation(Fallback, $"{key}: {problem} Default used: {defaultUsed}.", key);
        return warning;
    }

    /// <summary>A renamed name was read inside its rename window.</summary>
    public static Violation RenamedWarning(Rename rename, PackageVersion running)
    {
        ArgumentNullException.ThrowIfNull(rename);
        ArgumentNullException.ThrowIfNull(running);
        var since = rename.RenamedIn;
        var message = $"{rename.Old} was renamed to {rename.New} in {since}; still read in {since.Major}.{since.Minor}.x, refused from the next minor. Running {running}.";
        var warning = new Violation(Renamed, message, rename.Old);
        return warning;
    }

    /// <summary>
    /// A renamed name was used after its window. With <paramref name="defaultUsed"/> the call runs on the default and this is a warning; otherwise it is a fault.
    /// </summary>
    public static Violation Retired(Rename rename, PackageVersion running, bool defaultUsed)
    {
        ArgumentNullException.ThrowIfNull(rename);
        ArgumentNullException.ThrowIfNull(running);
        var head = $"{rename.Old} was renamed to {rename.New} in {rename.RenamedIn} and is no longer read";
        var result = defaultUsed
            ? new Violation(Renamed, $"{head}; default used. Running {running}.", rename.Old)
            : new Violation(Code, $"{head}. Running {running}. Set {rename.New}.", rename.Old);
        return result;
    }
}
