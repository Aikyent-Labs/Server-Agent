using System.Text.Json;
using System.Text.RegularExpressions;
using CloudOrc.Agent.Contracts.Provisioning;

namespace CloudOrc.ControlAgent.Provisioning;

public sealed record SpecValidation(bool Ok, string? ReasonCode, string? Message)
{
    public static readonly SpecValidation Valid = new(true, null, null);

    public static SpecValidation Invalid(string message) => new(false, ProvisioningReasonCodes.SpecInvalid, message);
}

/// <summary>
/// Checks a whole job before anything is stored or run: a bad job is refused with a clear message instead
/// of failing half way on the server. Every native step's parameters are parsed here too.
/// </summary>
public static partial class ProvisioningSpecValidator
{
    public const int DefaultMaxAttempts = 3;
    public const int DefaultTimeoutSeconds = 300;

    [GeneratedRegex("^[A-Za-z0-9_.:@-]{1,200}$")]
    private static partial Regex JobIdPattern();

    [GeneratedRegex("^[A-Za-z0-9_.:@-]{1,100}$")]
    private static partial Regex StepKeyPattern();

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,50}$")]
    private static partial Regex LockPattern();

    /// <summary>Local account name: what Windows accepts, kept to the safe set CloudOrc uses (max 20).</summary>
    [GeneratedRegex("^[A-Za-z0-9_.-]{1,20}$")]
    public static partial Regex UserNamePattern();

    /// <summary>Local group name (max 256, no characters Windows forbids).</summary>
    [GeneratedRegex("^[^\"/\\\\\\[\\]:;|=,+*?<>@]{1,256}$")]
    public static partial Regex GroupNamePattern();

    public static SpecValidation Validate(ProvisioningJobSpec? spec, bool scriptStepsAllowed, int maxScriptChars)
    {
        if (spec is null)
        {
            return SpecValidation.Invalid("Job spec is missing.");
        }

        if (string.IsNullOrWhiteSpace(spec.JobId) || !JobIdPattern().IsMatch(spec.JobId))
        {
            return SpecValidation.Invalid("jobId is required (1-200 of A-Z a-z 0-9 _ . : @ -).");
        }

        if (!ProvisioningJobKinds.IsKnown(spec.Kind))
        {
            return SpecValidation.Invalid($"kind '{spec.Kind}' is not one of customer, user, publish, other.");
        }

        if (!string.IsNullOrEmpty(spec.SlotClass) && !ProvisioningSlotClasses.IsKnown(spec.SlotClass))
        {
            return SpecValidation.Invalid($"slotClass '{spec.SlotClass}' is not one of fast, normal, heavy.");
        }

        if (spec.Priority is < -100 or > 100)
        {
            return SpecValidation.Invalid("priority must be between -100 and 100.");
        }

        if (spec.Steps.Count == 0 || spec.Steps.Count > ProvisioningProtocol.MaxSteps)
        {
            return SpecValidation.Invalid($"A job needs 1-{ProvisioningProtocol.MaxSteps} steps.");
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in spec.Steps)
        {
            if (string.IsNullOrWhiteSpace(step.Key) || !StepKeyPattern().IsMatch(step.Key))
            {
                return SpecValidation.Invalid($"Step key '{step.Key}' is invalid (1-100 of A-Z a-z 0-9 _ . : @ -).");
            }

            if (!keys.Add(step.Key))
            {
                return SpecValidation.Invalid($"Step key '{step.Key}' is used twice.");
            }
        }

        foreach (var step in spec.Steps)
        {
            var where = $"Step '{step.Key}'";
            if (!ProvisioningStepKinds.IsKnown(step.Kind))
            {
                return SpecValidation.Invalid($"{where}: kind '{step.Kind}' is not supported by this agent.");
            }

            if (!string.IsNullOrEmpty(step.SlotClass) && !ProvisioningSlotClasses.IsKnown(step.SlotClass))
            {
                return SpecValidation.Invalid($"{where}: slotClass '{step.SlotClass}' is invalid.");
            }

            if (step.MaxAttempts is < 1 or > 5)
            {
                return SpecValidation.Invalid($"{where}: maxAttempts must be 1-5.");
            }

            if (step.TimeoutSeconds is < 10 or > 7200)
            {
                return SpecValidation.Invalid($"{where}: timeoutSeconds must be 10-7200.");
            }

            foreach (var dep in step.DependsOn ?? [])
            {
                if (dep == step.Key)
                {
                    return SpecValidation.Invalid($"{where} depends on itself.");
                }

                if (!keys.Contains(dep))
                {
                    return SpecValidation.Invalid($"{where} depends on unknown step '{dep}'.");
                }
            }

            if (step.Locks is { Count: > 5 })
            {
                return SpecValidation.Invalid($"{where}: at most 5 locks.");
            }

            foreach (var name in step.Locks ?? [])
            {
                if (!LockPattern().IsMatch(name))
                {
                    return SpecValidation.Invalid($"{where}: lock name '{name}' is invalid.");
                }
            }

            var paramError = ValidateParameters(step, scriptStepsAllowed, maxScriptChars, out var reasonCode);
            if (paramError is not null)
            {
                return new SpecValidation(false, reasonCode ?? ProvisioningReasonCodes.SpecInvalid, $"{where}: {paramError}");
            }
        }

        if (HasCycle(spec.Steps))
        {
            return SpecValidation.Invalid("Step dependencies form a cycle.");
        }

        return SpecValidation.Valid;
    }

    private static string? ValidateParameters(ProvisioningStepSpec step, bool scriptStepsAllowed, int maxScriptChars, out string? reasonCode)
    {
        reasonCode = null;
        try
        {
            switch (step.Kind)
            {
                case ProvisioningStepKinds.FolderEnsure:
                {
                    var p = Parse<FolderEnsureParameters>(step);
                    if (p is null || p.Paths.Count == 0 || p.Paths.Count > 100)
                    {
                        return "paths: 1-100 folders required.";
                    }

                    return p.Paths.Select(LocalPathError).FirstOrDefault(e => e is not null);
                }

                case ProvisioningStepKinds.AclGrant:
                {
                    var p = Parse<AclGrantParameters>(step);
                    if (p is null)
                    {
                        return "parameters required.";
                    }

                    return LocalPathError(p.Path)
                           ?? (string.IsNullOrWhiteSpace(p.Identity) ? "identity required." : null)
                           ?? (NativeAcl.ParseRights(p.Rights) is null ? "rights must be read, readExecute, modify or fullControl." : null);
                }

                case ProvisioningStepKinds.UserEnsure:
                {
                    var p = Parse<UserEnsureParameters>(step);
                    if (p is null || string.IsNullOrEmpty(p.Username) || !UserNamePattern().IsMatch(p.Username))
                    {
                        return "username: 1-20 of A-Z a-z 0-9 _ . -.";
                    }

                    if (p.Password is { Length: > 127 } || (p.Password is not null && p.Password.IndexOfAny(['\r', '\n', '\0']) >= 0))
                    {
                        return "password: max 127 characters, no line breaks.";
                    }

                    return null;
                }

                case ProvisioningStepKinds.GroupEnsure:
                {
                    var p = Parse<GroupEnsureParameters>(step);
                    return p is null || string.IsNullOrEmpty(p.Name) || !GroupNamePattern().IsMatch(p.Name) ? "name: a valid local group name." : null;
                }

                case ProvisioningStepKinds.GroupAddMember:
                {
                    var p = Parse<GroupAddMemberParameters>(step);
                    if (p is null || string.IsNullOrEmpty(p.Username) || !UserNamePattern().IsMatch(p.Username))
                    {
                        return "username: 1-20 of A-Z a-z 0-9 _ . -.";
                    }

                    if (p.Groups.Count is 0 or > 20)
                    {
                        return "groups: 1-20 required.";
                    }

                    return p.Groups.Any(g => !(g.StartsWith("sid:", StringComparison.OrdinalIgnoreCase) || GroupNamePattern().IsMatch(g)))
                        ? "groups: a name or sid:S-1-...."
                        : null;
                }

                case ProvisioningStepKinds.InstallerCache:
                {
                    var p = Parse<InstallerCacheParameters>(step);
                    if (p is null || string.IsNullOrWhiteSpace(p.Source) || !Path.IsPathFullyQualified(p.Source))
                    {
                        return "source: a full local or UNC path.";
                    }

                    if (string.IsNullOrEmpty(p.Sha256) || p.Sha256.Length != 64 || !p.Sha256.All(Uri.IsHexDigit))
                    {
                        return "sha256: 64 hex characters required.";
                    }

                    return p.FileName is not null && (p.FileName.Length is 0 or > 200 || p.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        ? "fileName is invalid."
                        : null;
                }

                case ProvisioningStepKinds.DiskCheck:
                {
                    var p = Parse<DiskCheckParameters>(step);
                    return p is null || NativeDisk.NormalizeDrive(p.Drive) is null ? "drive: a drive letter." : p.MinFreeMb < 0 ? "minFreeMb must be >= 0." : null;
                }

                case ProvisioningStepKinds.PowerShell:
                {
                    if (!scriptStepsAllowed)
                    {
                        reasonCode = ProvisioningReasonCodes.ScriptStepsDisabled;
                        return "script steps are disabled on this agent.";
                    }

                    var p = Parse<PowerShellStepParameters>(step);
                    if (p is null || string.IsNullOrWhiteSpace(p.Script))
                    {
                        return "script required.";
                    }

                    return p.Script.Length > maxScriptChars ? $"script is longer than {maxScriptChars} characters." : null;
                }
            }
        }
        catch (JsonException ex)
        {
            return $"invalid parameters ({ex.Message}).";
        }

        return null;
    }

    public static T? Parse<T>(ProvisioningStepSpec step) where T : class =>
        step.Parameters.ValueKind is JsonValueKind.Object
            ? step.Parameters.Deserialize<T>(ProvisioningProtocol.JsonOptions)
            : null;

    /// <summary>Only fully-qualified local paths (X:\...). Never UNC, never relative, never device paths.</summary>
    public static string? LocalPathError(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 260)
        {
            return "path required (max 260).";
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal) || path.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0)
        {
            return $"path '{path}' must be a local folder like E:\\Customers\\X.";
        }

        return path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
            ? null
            : $"path '{path}' must be a local folder like E:\\Customers\\X.";
    }

    private static bool HasCycle(List<ProvisioningStepSpec> steps)
    {
        var deps = steps.ToDictionary(s => s.Key!, s => s.DependsOn ?? [], StringComparer.Ordinal);
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 1 = visiting, 2 = done

        bool Visit(string key)
        {
            if (state.TryGetValue(key, out var s))
            {
                return s == 1;
            }

            state[key] = 1;
            foreach (var d in deps[key])
            {
                if (Visit(d))
                {
                    return true;
                }
            }

            state[key] = 2;
            return false;
        }

        return deps.Keys.Any(Visit);
    }
}
