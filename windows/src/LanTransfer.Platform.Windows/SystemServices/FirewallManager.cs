using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LanTransfer.Platform.Windows.SystemServices;

/// <summary>防火墙检查结果（需求 3.8、设计 C7.3）。</summary>
public enum FirewallStatus
{
    Ok,
    NeedsRepair,
    Unavailable,
}

/// <summary>一条防火墙规则中参与判断的字段（从 INetFwRule 读出，便于单元测试）。</summary>
internal readonly record struct FirewallRuleInfo(
    string Name,
    string Grouping,
    string ApplicationName,
    bool Enabled,
    int Direction,
    int Action,
    int Protocol,
    int Profiles);

/// <summary>规则的归属：本程序规则组、系统“安全警报”弹窗为本程序生成的规则、其他（包括用户自己建立的规则）。</summary>
internal enum FirewallRuleOwner
{
    Other,
    AppGroup,
    SystemPrompt,
}

/// <summary>
/// Windows 防火墙规则管理（设计 C7.3、需求 3.4、3.5、3.8）：
/// 使用 INetFwPolicy2 检查与维护 TCP/UDP 入站允许规则（域 + 专用 + 公用，RemoteAddresses = LocalSubnet），
/// 并同时清除系统弹窗自动生成的本程序入站阻止规则（Q10）。
/// 只管理两类规则：Grouping 为 <see cref="RuleGroup"/> 的规则，以及系统弹窗生成的规则（无分组、程序路径为本程序、
/// 名称为本程序的文件说明或文件名）。用户自己建立的规则（包括阻止规则）既不删除，也不触发“需要修复”。
/// </summary>
public sealed class FirewallManager
{
    public const string RuleGroup = "LanTransfer";
    public const string TcpRuleName = "局域网传输（TCP 入站）";
    public const string UdpRuleName = "局域网传输（UDP 发现）";

    internal const int NetFwProfileDomain = 1;
    internal const int NetFwProfilePrivate = 2;
    internal const int NetFwProfilePublic = 4;

    /// <summary>RC-19：加入域的电脑连到公司网络时使用“域”配置文件，以前规则不覆盖它，入站被拦截而检查仍报告正常。</summary>
    internal const int TargetProfiles = NetFwProfileDomain | NetFwProfilePrivate | NetFwProfilePublic;
    private const int NetFwIpProtocolTcp = 6;
    private const int NetFwIpProtocolUdp = 17;
    private const int NetFwIpProtocolAny = 256;
    private const int NetFwRuleDirIn = 1;
    private const int NetFwActionBlock = 0;
    private const int NetFwActionAllow = 1;

    private readonly string _exePath;
    private readonly IReadOnlyList<string> _promptRuleNames;

    public FirewallManager(string? exePath = null)
    {
        _exePath = Path.GetFullPath(exePath ?? Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty);
        _promptRuleNames = PromptRuleNames(_exePath);
    }

    public FirewallStatus CheckStatus()
    {
        if (string.IsNullOrEmpty(_exePath))
        {
            return FirewallStatus.Unavailable;
        }

        try
        {
            var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (policyType is null)
            {
                return FirewallStatus.Unavailable;
            }

            dynamic? policy = Activator.CreateInstance(policyType);
            if (policy is null)
            {
                return FirewallStatus.Unavailable;
            }

            bool domainEnabled = policy.FirewallEnabled(NetFwProfileDomain);
            bool privateEnabled = policy.FirewallEnabled(NetFwProfilePrivate);
            bool publicEnabled = policy.FirewallEnabled(NetFwProfilePublic);
            int requiredProfiles = (domainEnabled ? NetFwProfileDomain : 0) | (privateEnabled ? NetFwProfilePrivate : 0) | (publicEnabled ? NetFwProfilePublic : 0);
            if (requiredProfiles == 0)
            {
                return FirewallStatus.Ok;
            }

            var rules = new List<FirewallRuleInfo>();
            foreach (dynamic rule in policy.Rules)
            {
                if (ReadRule((object)rule) is FirewallRuleInfo info)
                {
                    rules.Add(info);
                }
            }

            // RC-19：组策略不合并本地规则（1）或阻止全部入站（2）时，本程序的规则不起作用（设计 C7.3）
            int modifyState = policy.LocalPolicyModifyState;
            return Evaluate(rules, requiredProfiles, _exePath, _promptRuleNames, modifyState);
        }
        catch
        {
            return FirewallStatus.Unavailable;
        }
    }

    /// <summary>需要管理员权限：删除本组规则与系统弹窗生成的本程序阻止规则后重新创建允许规则（--repair-firewall）。</summary>
    public bool RepairRules()
    {
        if (string.IsNullOrEmpty(_exePath))
        {
            return false;
        }

        try
        {
            var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            var ruleType = Type.GetTypeFromProgID("HNetCfg.FWRule");
            if (policyType is null || ruleType is null)
            {
                return false;
            }

            dynamic? policy = Activator.CreateInstance(policyType);
            if (policy is null)
            {
                return false;
            }

            RemoveManagedRules(policy, forUninstall: false);
            AddAllowRule(policy, ruleType, TcpRuleName, NetFwIpProtocolTcp);
            AddAllowRule(policy, ruleType, UdpRuleName, NetFwIpProtocolUdp);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>需要管理员权限：卸载时删除本组规则和系统弹窗为本程序生成的规则（--remove-firewall）。</summary>
    public bool RemoveRules()
    {
        try
        {
            var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
            if (policyType is null)
            {
                return false;
            }

            dynamic? policy = Activator.CreateInstance(policyType);
            if (policy is null)
            {
                return false;
            }

            RemoveManagedRules(policy, forUninstall: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>以 UAC 提权启动自身执行 --repair-firewall 并等待退出；用户取消返回 false（3.8）。</summary>
    public async Task<bool> LaunchElevatedRepairAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_exePath) || !File.Exists(_exePath))
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo(_exePath, "--repair-firewall")
            {
                UseShellExecute = true,
                Verb = "runas",
            };
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return false;
            }

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            return proc.ExitCode == 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223 /* ERROR_CANCELLED */)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判断规则归属。Grouping 为本程序规则组的规则属于本程序（含旧安装路径留下的规则）；
    /// 无分组、入站、程序路径为本程序且名称为文件说明或文件名的规则视为系统弹窗生成（用户在弹窗中点了取消或只允许部分网络）。
    /// </summary>
    internal static FirewallRuleOwner Classify(FirewallRuleInfo rule, string exePath, IReadOnlyCollection<string> promptRuleNames)
    {
        if (string.Equals(rule.Grouping, RuleGroup, StringComparison.OrdinalIgnoreCase))
        {
            return FirewallRuleOwner.AppGroup;
        }

        if (rule.Grouping.Length == 0 &&
            rule.Direction == NetFwRuleDirIn &&
            SameProgram(rule.ApplicationName, exePath) &&
            promptRuleNames.Any(n => string.Equals(n, rule.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return FirewallRuleOwner.SystemPrompt;
        }

        return FirewallRuleOwner.Other;
    }

    /// <summary>
    /// 启动检查（3.8）：<paramref name="requiredProfiles"/> 中每个配置文件都要有已启用、覆盖 TCP 与 UDP 的本程序入站允许规则；
    /// 本程序规则组或系统弹窗生成的已启用阻止规则需要修复（修复会删除它们）。用户自己建立的阻止规则不算需要修复。
    /// <paramref name="localPolicyModifyState"/> 是 INetFwPolicy2.LocalPolicyModifyState：不为 0 时本地规则不起作用，显示警告（RC-19）。
    /// </summary>
    internal static FirewallStatus Evaluate(IEnumerable<FirewallRuleInfo> rules, int requiredProfiles, string exePath, IReadOnlyCollection<string> promptRuleNames, int localPolicyModifyState = 0)
    {
        if (requiredProfiles == 0)
        {
            return FirewallStatus.Ok;
        }

        if (localPolicyModifyState != 0)
        {
            return FirewallStatus.NeedsRepair;
        }

        var tcpAllowProfiles = 0;
        var udpAllowProfiles = 0;
        foreach (var rule in rules)
        {
            if (!rule.Enabled || rule.Direction != NetFwRuleDirIn || !SameProgram(rule.ApplicationName, exePath))
            {
                continue;
            }

            if ((rule.Profiles & requiredProfiles) == 0)
            {
                continue;
            }

            var proto = rule.Protocol;
            if (rule.Action == NetFwActionBlock)
            {
                if ((proto == NetFwIpProtocolTcp || proto == NetFwIpProtocolUdp || proto == NetFwIpProtocolAny) &&
                    Classify(rule, exePath, promptRuleNames) != FirewallRuleOwner.Other)
                {
                    return FirewallStatus.NeedsRepair;
                }

                continue;
            }

            if (rule.Action == NetFwActionAllow)
            {
                if (proto == NetFwIpProtocolTcp || proto == NetFwIpProtocolAny)
                {
                    tcpAllowProfiles |= rule.Profiles;
                }

                if (proto == NetFwIpProtocolUdp || proto == NetFwIpProtocolAny)
                {
                    udpAllowProfiles |= rule.Profiles;
                }
            }
        }

        var tcpOk = (tcpAllowProfiles & requiredProfiles) == requiredProfiles;
        var udpOk = (udpAllowProfiles & requiredProfiles) == requiredProfiles;
        return tcpOk && udpOk ? FirewallStatus.Ok : FirewallStatus.NeedsRepair;
    }

    /// <summary>系统弹窗为程序生成规则时使用的名称：可执行文件的“文件说明”，没有时为文件名。</summary>
    internal static IReadOnlyList<string> PromptRuleNames(string exePath)
    {
        var names = new List<string>();
        if (string.IsNullOrEmpty(exePath))
        {
            return names;
        }

        names.Add(Path.GetFileName(exePath));
        try
        {
            if (File.Exists(exePath) && FileVersionInfo.GetVersionInfo(exePath).FileDescription is { Length: > 0 } desc)
            {
                names.Add(desc.Trim());
            }
        }
        catch
        {
        }

        return names;
    }

    /// <summary>
    /// 删除本程序管理的规则：本程序规则组的全部规则，以及系统弹窗生成的阻止规则（卸载时连同其允许规则一起删除）。
    /// 先枚举收集规则对象，再逐个按对象删除，不按名称删除，避免误删其他程序或用户的同名规则。
    /// </summary>
    private void RemoveManagedRules(dynamic policy, bool forUninstall)
    {
        var toRemove = new List<object>();
        foreach (dynamic rule in policy.Rules)
        {
            if (ReadRule((object)rule) is not FirewallRuleInfo info)
            {
                continue;
            }

            var owner = Classify(info, _exePath, _promptRuleNames);
            if (owner == FirewallRuleOwner.AppGroup ||
                (owner == FirewallRuleOwner.SystemPrompt && (forUninstall || info.Action == NetFwActionBlock)))
            {
                toRemove.Add((object)rule);
            }
        }

        foreach (var rule in toRemove)
        {
            RemoveRuleObject((object)policy, rule);
        }
    }

    /// <summary>
    /// INetFwRules 只能按名称删除，而名称不唯一。先把要删除的规则对象改成唯一的临时名称，再按该名称删除，
    /// 保证删除的正是这条规则；删除失败时恢复原名称。
    /// </summary>
    private static void RemoveRuleObject(object policyObj, object ruleObj)
    {
        dynamic policy = policyObj;
        dynamic rule = ruleObj;
        string? original = null;
        try
        {
            original = rule.Name as string;
            var unique = $"{RuleGroup}.remove.{Guid.NewGuid():N}";
            rule.Name = unique;
            policy.Rules.Remove(unique);
        }
        catch
        {
            if (original is not null)
            {
                try
                {
                    rule.Name = original;
                }
                catch
                {
                }
            }
        }
    }

    private static FirewallRuleInfo? ReadRule(object ruleObj)
    {
        try
        {
            dynamic rule = ruleObj;
            return new FirewallRuleInfo(
                rule.Name as string ?? string.Empty,
                rule.Grouping as string ?? string.Empty,
                rule.ApplicationName as string ?? string.Empty,
                (bool)rule.Enabled,
                (int)rule.Direction,
                (int)rule.Action,
                (int)rule.Protocol,
                (int)rule.Profiles);
        }
        catch
        {
            return null;
        }
    }

    private static bool SameProgram(string app, string exePath) =>
        !string.IsNullOrEmpty(app) &&
        !string.IsNullOrEmpty(exePath) &&
        string.Equals(NormalizePath(app), NormalizePath(exePath), StringComparison.OrdinalIgnoreCase);

    private void AddAllowRule(dynamic policy, Type ruleType, string name, int protocol)
    {
        dynamic rule = Activator.CreateInstance(ruleType)!;
        rule.Name = name;
        rule.Grouping = RuleGroup;
        rule.ApplicationName = _exePath;
        rule.Protocol = protocol;
        rule.Direction = NetFwRuleDirIn;
        rule.Action = NetFwActionAllow;
        rule.Profiles = TargetProfiles;
        rule.RemoteAddresses = "LocalSubnet";
        rule.Enabled = true;
        policy.Rules.Add(rule);
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
        }
        catch
        {
            return path;
        }
    }
}
