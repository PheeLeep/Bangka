using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Serialization;

namespace bangka_lib.Objects;

[XmlRoot("systemdservice")]
public class SystemdServiceConfig
{
    [XmlElement("serviceName")]
    public string ServiceName { get; set; } = string.Empty;

    [XmlElement("description")]
    public string Description { get; set; } = string.Empty;

    // Retained for metadata/back-compat, but the unit no longer emits User=: services
    // run under a systemd DynamicUser (see ToUnitFileContent). Kept so older packages
    // still deserialize and so the value can be surfaced informationally.
    [XmlElement("user")]
    public string User { get; set; } = "www-data";

    // systemd StateDirectory (relative to /var/lib), e.g. "bangka/<name>". Set at
    // deploy time. Gives the DynamicUser a persistent, auto-owned data directory.
    [XmlElement("stateDirectory")]
    public string StateDirectory { get; set; } = string.Empty;

    [XmlElement("workingDirectory")]
    public string WorkingDirectory { get; set; } = string.Empty;

    [XmlElement("execStart")]
    public string ExecStart { get; set; } = string.Empty;

    [XmlElement("restartPolicy")]
    public string RestartPolicy { get; set; } = "on-failure";

    [XmlElement("restartSec")]
    public int RestartSec { get; set; } = 5;

    [XmlElement("environment")]
    public string Environment { get; set; } = "Production";

    [XmlElement("aspNetPort")]
    public int AspNetPort { get; set; } = 5000;

    // Optional resource caps for small hosts, e.g. MemoryMax "256M", CPUQuota "50%".
    [XmlElement("memoryMax")]
    public string MemoryMax { get; set; } = string.Empty;

    [XmlElement("cpuQuota")]
    public string CpuQuota { get; set; } = string.Empty;

    [XmlElement("environmentFile")]
    public string EnvironmentFile { get; set; } = string.Empty;

    public static SystemdServiceConfig Deserialize(string xmlPath)
    {
        var serializer = new XmlSerializer(typeof(SystemdServiceConfig));
        using var reader = new StreamReader(xmlPath);
        return (SystemdServiceConfig)serializer.Deserialize(reader)!;
    }

    public void Serialize(string xmlPath)
    {
        var serializer = new XmlSerializer(typeof(SystemdServiceConfig));
        using var writer = new StreamWriter(xmlPath);
        serializer.Serialize(writer, this);
    }

    /// <summary>
    /// Validates fields that are written verbatim into the systemd unit file. A
    /// newline in any of them would let a crafted package inject extra directives
    /// (e.g. ExecStartPre) that systemd runs as root. Call before writing the unit.
    /// (User is no longer emitted — the service runs under a DynamicUser — so it is
    /// not validated here.)
    /// </summary>
    public IEnumerable<string> Validate()
    {
        if (Description.IndexOfAny(new[] { '\n', '\r', '%' }) >= 0)
            yield return "Service description must not contain line breaks or '%'.";
        if (MemoryMax.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(MemoryMax, "^[0-9]{1,6}[KMG]?$"))
            yield return $"Invalid memoryMax '{MemoryMax}' (e.g. 256M).";
        if (CpuQuota.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(CpuQuota, "^[0-9]{1,4}%$"))
            yield return $"Invalid cpuQuota '{CpuQuota}' (e.g. 50%).";
        if (!System.Text.RegularExpressions.Regex.IsMatch(Environment ?? "", "^[A-Za-z0-9_-]*$"))
            yield return $"Invalid environment name '{Environment}'.";
    }

    public string ToUnitFileContent()
    {
        return $"""
[Unit]
Description={Description}
After=network.target

[Service]
Type=simple
DynamicUser=yes
{(string.IsNullOrWhiteSpace(StateDirectory) ? "" : $"StateDirectory={StateDirectory}\n")}WorkingDirectory={WorkingDirectory}
ExecStart={ExecStart}
Restart={RestartPolicy}
RestartSec={RestartSec}
Environment=ASPNETCORE_ENVIRONMENT={Environment}
Environment=ASPNETCORE_URLS=http://0.0.0.0:{AspNetPort}
Environment=DOTNET_gcServer=0
{(string.IsNullOrWhiteSpace(EnvironmentFile) ? "" : $"EnvironmentFile={EnvironmentFile}\n")}SyslogIdentifier={ServiceName}
StandardOutput=journal
StandardError=journal
{(string.IsNullOrWhiteSpace(MemoryMax) ? "" : $"MemoryMax={MemoryMax}\n")}{(string.IsNullOrWhiteSpace(CpuQuota) ? "" : $"CPUQuota={CpuQuota}\n")}NoNewPrivileges=yes
PrivateTmp=yes
PrivateDevices=yes
ProtectSystem=strict
ProtectHome=yes
ProtectKernelTunables=yes
ProtectKernelModules=yes
ProtectControlGroups=yes
RestrictSUIDSGID=yes
LockPersonality=yes

[Install]
WantedBy=multi-user.target
""";
    }
}
