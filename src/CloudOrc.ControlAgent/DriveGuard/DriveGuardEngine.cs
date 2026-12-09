using CloudOrc.Agent.Contracts.DriveGuard;

namespace CloudOrc.ControlAgent.DriveGuard;

/// <summary>Server facts read once per round (volumes and machine-wide SUBST letters).</summary>
public sealed record DriveGuardSnapshot(IReadOnlyList<char> Volumes, IReadOnlyDictionary<char, string> MachineSubst);

/// <summary>Result of one round over the whole policy.</summary>
public sealed record DriveGuardRound(
    DriveGuardSnapshot Snapshot,
    IReadOnlyList<DriveGuardUserStatus> Users,
    IReadOnlyList<DriveGuardIssue> ServerIssues);

/// <summary>What the launcher check decided.</summary>
public sealed record DriveGuardLaunchDecision(DriveGuardPipeResponse Response, DriveGuardUserStatus? Status);

/// <summary>
/// The rules, in one place. For every customer user in the policy:
/// <list type="bullet">
/// <item>C: and the allowed drive are never denied (a Deny left on the allowed physical drive is removed);</item>
/// <item>every other real volume root gets the per-user root-only Deny RX (same ACE the backend used to set with
/// icacls), including volumes added later;</item>
/// <item>virtual mode hides the customer's own physical volume too - unless its tally.ini still points Tally at a
/// physical path (then Tally would lose its data: kept visible and reported);</item>
/// <item>a machine-wide SUBST letter of another customer (or of no customer) gets the Deny on its target folder,
/// so it disappears from this user's Tally.</item>
/// </list>
/// Server level: a machine-wide SUBST letter whose folder belongs to no customer is "stray" - reported, and removed
/// when the policy allows it. Only drive roots and SUBST target folders are touched, never files, never admin or
/// service accounts (only SIDs of users in the policy).
/// </summary>
public sealed class DriveGuardEngine(IDriveGuardPlatform platform)
{
    private const string MountsRoot = @"C:\ProgramData\Cloude\Mounts";

    public DriveGuardSnapshot ReadSnapshot() => new(platform.RealVolumes(), platform.MachineSubst());

    /// <summary>Full round: server-level SUBST handling, then every user.</summary>
    public DriveGuardRound Run(DriveGuardPolicy policy, DateTimeOffset now, bool apply = true)
    {
        var snapshot = ReadSnapshot();
        var serverIssues = new List<DriveGuardIssue>();
        if (snapshot.Volumes.Count == 0)
        {
            // Without a volume list nothing is touched (a wrong list could deny the wrong root).
            serverIssues.Add(new DriveGuardIssue { Code = DriveGuardIssueCodes.NoVolumes, Detail = "No local volumes could be read." });
            return new DriveGuardRound(snapshot, [], serverIssues);
        }

        snapshot = HandleStraySubst(policy, snapshot, serverIssues, apply);
        var users = new List<DriveGuardUserStatus>();
        foreach (var user in policy.Users)
        {
            if (string.IsNullOrWhiteSpace(user.Username))
            {
                continue;
            }

            users.Add(CheckUser(policy, user, snapshot, now, apply));
        }

        return new DriveGuardRound(snapshot, users, serverIssues);
    }

    /// <summary>One user now (sign-in, launcher request).</summary>
    public DriveGuardUserStatus CheckUser(DriveGuardPolicy policy, DriveGuardUserPolicy user, DriveGuardSnapshot snapshot, DateTimeOffset now, bool apply = true)
    {
        var username = user.Username!.Trim();
        var mode = NormalizeMode(user.Mode);
        var allowed = Letter(user.AllowedLetter);
        var physical = Letter(user.PhysicalLetter);
        var fixedList = new List<string>();
        var issues = new List<DriveGuardIssue>();
        var hidden = new List<string>();

        var sid = platform.ResolveSid(username);
        if (sid is null)
        {
            issues.Add(new DriveGuardIssue { Code = DriveGuardIssueCodes.UserNotFound, Detail = $"Windows user {username} does not exist on this server." });
            return Status(username, DriveGuardStates.Warning, mode, AllowedSet(mode, allowed, physical, false), hidden, fixedList, issues, now);
        }

        if (allowed is null)
        {
            issues.Add(new DriveGuardIssue { Code = DriveGuardIssueCodes.DenyFailed, Detail = "The policy has no allowed drive for this user." });
            return Status(username, DriveGuardStates.Failed, mode, ["C"], hidden, fixedList, issues, now);
        }

        // Virtual mode keeps the own physical volume visible only while Tally still reads a physical Data= path.
        var keepOwnVolume = false;
        if (mode == DriveGuardModes.Virtual && physical is { } ownVolume && !string.IsNullOrWhiteSpace(user.WorkspaceRoot))
        {
            if (platform.TallyDataOnVirtual(user.WorkspaceRoot!, allowed.Value) == false)
            {
                keepOwnVolume = true;
                issues.Add(new DriveGuardIssue
                {
                    Code = DriveGuardIssueCodes.TallyDataOnPhysical,
                    Letter = ownVolume.ToString(),
                    Detail = "tally.ini Data= points to a physical path; the physical drive stays visible until it is moved to the virtual drive."
                });
            }
        }

        var allowedSet = AllowedSet(mode, allowed, physical, keepOwnVolume);
        foreach (var volume in snapshot.Volumes)
        {
            var root = volume + @":\";
            var shouldSee = allowedSet.Contains(volume.ToString());
            try
            {
                var denied = platform.HasDeny(root, sid);
                if (shouldSee)
                {
                    if (volume != 'C' && denied)
                    {
                        if (apply)
                        {
                            platform.RemoveDeny(root, sid);
                            fixedList.Add($"remove-deny:{volume}");
                        }
                        else
                        {
                            issues.Add(new DriveGuardIssue { Code = DriveGuardIssueCodes.AllowedDenied, Letter = volume.ToString() });
                        }
                    }

                    continue;
                }

                if (denied)
                {
                    hidden.Add(volume.ToString());
                    continue;
                }

                if (apply)
                {
                    platform.AddDeny(root, sid);
                    fixedList.Add($"deny:{volume}");
                    hidden.Add(volume.ToString());
                }
                else
                {
                    issues.Add(new DriveGuardIssue { Code = DriveGuardIssueCodes.DenyMissing, Letter = volume.ToString() });
                }
            }
            catch (Exception ex)
            {
                issues.Add(new DriveGuardIssue { Code = DriveGuardIssueCodes.DenyFailed, Letter = volume.ToString(), Detail = Short(ex.Message) });
            }
        }

        // Machine-wide letters of other customers (or of nobody): deny the target folder for this user.
        foreach (var (letter, target) in snapshot.MachineSubst)
        {
            if (letter == 'C' || allowedSet.Contains(letter.ToString()) || IsOwnTarget(user, target))
            {
                continue;
            }

            if (!IsCustomerDataLocation(target) || !platform.DirectoryExists(target))
            {
                continue; // a C: system folder letter is not ours; a dead target shows nothing in Tally
            }

            try
            {
                if (platform.HasDeny(target, sid))
                {
                    continue;
                }

                if (apply)
                {
                    platform.AddDeny(target, sid);
                    fixedList.Add($"deny-subst:{letter}");
                    issues.Add(new DriveGuardIssue { Code = DriveGuardIssueCodes.ForeignSubstDenied, Letter = letter.ToString(), Detail = target });
                }
                else
                {
                    issues.Add(new DriveGuardIssue { Code = DriveGuardIssueCodes.DenyMissing, Letter = letter.ToString(), Detail = target });
                }
            }
            catch (Exception ex)
            {
                issues.Add(new DriveGuardIssue { Code = DriveGuardIssueCodes.DenyFailed, Letter = letter.ToString(), Detail = Short(ex.Message) });
            }
        }

        var state = issues.Any(i => i.Code is DriveGuardIssueCodes.DenyFailed or DriveGuardIssueCodes.DenyMissing or DriveGuardIssueCodes.AllowedDenied)
            ? DriveGuardStates.Failed
            : fixedList.Count > 0
                ? DriveGuardStates.Fixed
                : issues.Any(i => i.Code is not DriveGuardIssueCodes.ForeignSubstDenied)
                    ? DriveGuardStates.Warning
                    : DriveGuardStates.Ok;
        return Status(username, state, mode, allowedSet.OrderBy(x => x, StringComparer.Ordinal).ToList(), hidden, fixedList, issues, now);
    }

    /// <summary>
    /// Launcher check. <paramref name="visible"/> = drives the user can open in its own session (what Tally lists).
    /// First call: wrong -> fix now and answer "recheck". Final call: still wrong -> "wrong" (the launcher blocks in
    /// block mode, starts Tally in warn mode).
    /// </summary>
    public DriveGuardLaunchDecision CheckLaunch(DriveGuardPolicy? policy, string username, IReadOnlyList<string> visible, bool final, DateTimeOffset now)
    {
        var launchMode = policy?.LaunchMode == DriveGuardLaunchModes.Block ? DriveGuardLaunchModes.Block : DriveGuardLaunchModes.Warn;
        var user = policy is { Enabled: true }
            ? policy.Users.FirstOrDefault(u => string.Equals(u.Username?.Trim(), username, StringComparison.OrdinalIgnoreCase))
            : null;
        if (policy is null || user is null || Letter(user.AllowedLetter) is null)
        {
            return new DriveGuardLaunchDecision(new DriveGuardPipeResponse
            {
                Ok = true,
                Verdict = DriveGuardVerdicts.NotManaged,
                LaunchMode = launchMode,
                Message = "No drive policy for this user."
            }, null);
        }

        var snapshot = ReadSnapshot();
        var mode = NormalizeMode(user.Mode);
        var allowed = Letter(user.AllowedLetter);
        var physical = Letter(user.PhysicalLetter);
        var keepOwn = mode == DriveGuardModes.Virtual && physical is not null && allowed is not null
            && !string.IsNullOrWhiteSpace(user.WorkspaceRoot)
            && platform.TallyDataOnVirtual(user.WorkspaceRoot!, allowed.Value) == false;
        var expected = AllowedSet(mode, allowed, physical, keepOwn);
        var seen = new HashSet<string>(visible.Select(v => Letter(v)?.ToString()).Where(v => v is not null)!, StringComparer.Ordinal);
        // Only letters the guard can hide count as "wrong": real volumes and machine-wide SUBST letters. A CD/ISO,
        // a network share or a TSplus-redirected client drive is no other customer's data and must never block Tally.
        var manageable = new HashSet<string>(
            snapshot.Volumes.Select(v => v.ToString()).Concat(snapshot.MachineSubst.Keys.Select(k => k.ToString())),
            StringComparer.Ordinal);
        var unexpected = seen.Where(v => !expected.Contains(v) && manageable.Contains(v)).OrderBy(v => v, StringComparer.Ordinal).ToList();
        var missing = expected.Where(v => !seen.Contains(v)).OrderBy(v => v, StringComparer.Ordinal).ToList();
        var allowedList = expected.OrderBy(v => v, StringComparer.Ordinal).ToList();

        if (unexpected.Count == 0 && missing.Count == 0)
        {
            return new DriveGuardLaunchDecision(new DriveGuardPipeResponse
            {
                Ok = true,
                Verdict = DriveGuardVerdicts.Ok,
                LaunchMode = launchMode,
                Allowed = allowedList
            }, null);
        }

        if (!final)
        {
            var status = CheckUser(policy, user, snapshot, now, apply: true);
            return new DriveGuardLaunchDecision(new DriveGuardPipeResponse
            {
                Ok = true,
                Verdict = DriveGuardVerdicts.Recheck,
                LaunchMode = launchMode,
                Allowed = allowedList,
                Unexpected = unexpected,
                Missing = missing,
                Message = "Drive rules were applied; check again."
            }, status);
        }

        if (unexpected.Count == 0)
        {
            // Only the own drive is missing: nobody else's data is visible, so Tally starts (it shows its own
            // error for a missing data path) and support sees the report.
            return new DriveGuardLaunchDecision(new DriveGuardPipeResponse
            {
                Ok = true,
                Verdict = DriveGuardVerdicts.Ok,
                LaunchMode = launchMode,
                Allowed = allowedList,
                Missing = missing,
                Message = "Own drive is not visible yet; reported to support."
            }, new DriveGuardUserStatus
            {
                Username = user.Username!.Trim(),
                State = DriveGuardStates.Warning,
                Mode = mode,
                AllowedLetters = allowedList,
                Issues = [new DriveGuardIssue { Code = DriveGuardIssueCodes.LaunchWrongDrives, Detail = $"Own drive {string.Join(",", missing)} not visible when Tally opened." }],
                LaunchVisible = seen.OrderBy(v => v, StringComparer.Ordinal).ToList(),
                CheckedAt = now
            });
        }

        var issue = new DriveGuardIssue
        {
            Code = DriveGuardIssueCodes.LaunchWrongDrives,
            Detail = $"Tally would show {string.Join(",", seen.OrderBy(v => v, StringComparer.Ordinal))}; allowed {string.Join(",", allowedList)}."
        };
        var wrong = new DriveGuardUserStatus
        {
            Username = user.Username!.Trim(),
            State = DriveGuardStates.Failed,
            Mode = mode,
            AllowedLetters = allowedList,
            Issues = [issue],
            LaunchVisible = seen.OrderBy(v => v, StringComparer.Ordinal).ToList(),
            CheckedAt = now
        };
        return new DriveGuardLaunchDecision(new DriveGuardPipeResponse
        {
            Ok = launchMode != DriveGuardLaunchModes.Block,
            Verdict = DriveGuardVerdicts.Wrong,
            LaunchMode = launchMode,
            Allowed = allowedList,
            Unexpected = unexpected,
            Missing = missing,
            Message = launchMode == DriveGuardLaunchModes.Block
                ? "Tally cannot start because the drive setup of this account is not correct. Please contact support."
                : "Drive list is not correct; reported to support."
        }, wrong);
    }

    private DriveGuardSnapshot HandleStraySubst(DriveGuardPolicy policy, DriveGuardSnapshot snapshot, List<DriveGuardIssue> issues, bool apply)
    {
        var remaining = new Dictionary<char, string>(snapshot.MachineSubst);
        foreach (var (letter, target) in snapshot.MachineSubst)
        {
            if (letter == 'C' || !IsCustomerDataLocation(target) || BelongsToCustomer(policy, target))
            {
                continue;
            }

            if (apply && policy.RemoveStraySubst)
            {
                if (platform.RemoveMachineSubst(letter))
                {
                    remaining.Remove(letter);
                    issues.Add(new DriveGuardIssue { Code = DriveGuardIssueCodes.StraySubstRemoved, Letter = letter.ToString(), Detail = target });
                    continue;
                }
            }

            issues.Add(new DriveGuardIssue { Code = DriveGuardIssueCodes.StraySubst, Letter = letter.ToString(), Detail = target });
        }

        return remaining.Count == snapshot.MachineSubst.Count ? snapshot : snapshot with { MachineSubst = remaining };
    }

    /// <summary>
    /// Customer data lives on data volumes or behind C:\ProgramData\Cloude\Mounts junctions. Any other C: folder
    /// (a tool's own SUBST) is never touched.
    /// </summary>
    internal static bool IsCustomerDataLocation(string target)
    {
        var t = target.TrimEnd('\\');
        if (t.Length < 2 || t[1] != ':')
        {
            return false;
        }

        if (char.ToUpperInvariant(t[0]) != 'C')
        {
            return true;
        }

        return IsUnder(t, MountsRoot);
    }

    private static bool BelongsToCustomer(DriveGuardPolicy policy, string target) =>
        policy.CustomerFolders.Any(f => !string.IsNullOrWhiteSpace(f) && (IsUnder(target, f) || IsUnder(f, target)))
        || policy.Users.Any(u => !string.IsNullOrWhiteSpace(u.WorkspaceRoot) && IsUnder(target, u.WorkspaceRoot!));

    private static bool IsOwnTarget(DriveGuardUserPolicy user, string target)
    {
        if (!string.IsNullOrWhiteSpace(user.WorkspaceRoot) && IsUnder(target, user.WorkspaceRoot!))
        {
            return true;
        }

        return IsUnder(target, Path.Combine(MountsRoot, user.Username!.Trim().ToLowerInvariant()));
    }

    internal static bool IsUnder(string child, string parent)
    {
        var c = child.TrimEnd('\\');
        var p = parent.TrimEnd('\\');
        if (p.Length == 0)
        {
            return false;
        }

        return c.Equals(p, StringComparison.OrdinalIgnoreCase)
            || c.StartsWith(p + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> AllowedSet(string mode, char? allowed, char? physical, bool keepOwnVolume)
    {
        var set = new HashSet<string>(StringComparer.Ordinal) { "C" };
        if (allowed is { } a)
        {
            set.Add(a.ToString());
        }

        if (mode == DriveGuardModes.Virtual && keepOwnVolume && physical is { } p)
        {
            set.Add(p.ToString());
        }

        return set;
    }

    internal static string NormalizeMode(string? mode) =>
        string.Equals(mode?.Trim(), DriveGuardModes.Physical, StringComparison.OrdinalIgnoreCase) ? DriveGuardModes.Physical : DriveGuardModes.Virtual;

    internal static char? Letter(string? value)
    {
        var v = (value ?? string.Empty).Trim().TrimEnd('\\').TrimEnd(':').ToUpperInvariant();
        return v.Length == 1 && v[0] is >= 'A' and <= 'Z' ? v[0] : null;
    }

    private static string Short(string message) => message.Length > 200 ? message[..200] : message;

    private static DriveGuardUserStatus Status(
        string username,
        string state,
        string mode,
        IReadOnlyCollection<string> allowed,
        List<string> hidden,
        List<string> fixedList,
        List<DriveGuardIssue> issues,
        DateTimeOffset now) => new()
        {
            Username = username,
            State = state,
            Mode = mode,
            AllowedLetters = allowed.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            HiddenLetters = hidden.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            Fixed = fixedList,
            Issues = issues,
            CheckedAt = now
        };
}
