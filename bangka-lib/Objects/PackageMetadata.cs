using System;
using System.Collections.Generic;
using System.Xml.Serialization;

namespace bangka_lib.Objects;

[XmlRoot("metadata")]
public class PackageMetadata
{
    [XmlElement("name")]
    public string Name { get; set; } = string.Empty;

    [XmlElement("version")]
    public string Version { get; set; } = string.Empty;

    [XmlElement("description")]
    public string Description { get; set; } = string.Empty;

    [XmlElement("author")]
    public string Author { get; set; } = string.Empty;

    [XmlElement("aspPort")]
    public int AspPort { get; set; } = 5000;

    [XmlElement("aspEnvironment")]
    public string AspEnvironment { get; set; } = "Production";

    [XmlElement("dotnetRuntime")]
    public string DotnetRuntime { get; set; } = "net8.0";

    [XmlElement("checksum")]
    public string Checksum { get; set; } = string.Empty;

    [XmlElement("builtAt")]
    public string BuiltAt { get; set; } = string.Empty;

    [XmlElement("hasCloudflare")]
    public bool HasCloudflare { get; set; } = false;

    [XmlElement("entryDll")]
    public string EntryDll { get; set; } = string.Empty;

    [XmlArray("requiredEnvKeys")]
    [XmlArrayItem("key")]
    public List<string> RequiredEnvKeys { get; set; } = new();

    /// <summary>
    /// Relative or absolute path for persistent user-generated data.
    /// If relative, resolved against the install base at deploy time.
    /// Empty means no managed data directory.
    /// </summary>
    [XmlElement("dataPath")]
    public string DataPath { get; set; } = string.Empty;

    public static PackageMetadata Deserialize(string xmlPath)
    {
        var serializer = new XmlSerializer(typeof(PackageMetadata));
        using var reader = new StreamReader(xmlPath);
        return (PackageMetadata)serializer.Deserialize(reader)!;
    }

    public void Serialize(string xmlPath)
    {
        var serializer = new XmlSerializer(typeof(PackageMetadata));
        using var writer = new StreamWriter(xmlPath);
        serializer.Serialize(writer, this);
    }

    /// <summary>
    /// Validates every field that gets interpolated into a remote shell command or
    /// the systemd unit file. Metadata comes from an untrusted .bangka archive, so
    /// this is the trust boundary — call it immediately after Deserialize and abort
    /// the deploy on any returned error. Returns an empty sequence when safe.
    /// </summary>
    public IEnumerable<string> Validate()
    {
        if (!ShellUtil.IsValidServiceName(Name))
            yield return $"Invalid package name '{Name}'. Allowed: letters, digits, and _ . @ - (must start alphanumeric).";
        if (!ShellUtil.IsValidVersion(Version))
            yield return $"Invalid version '{Version}'. Allowed: letters, digits, and . _ + - (must start alphanumeric).";
        if (!ShellUtil.IsValidFileName(EntryDll))
            yield return $"Invalid entry DLL '{EntryDll}'. Must be a bare filename with no path separators.";
        if (!ShellUtil.IsSafeDataPath(DataPath))
            yield return $"Unsafe data path '{DataPath}'. Absolute paths must sit under /home,/srv,/opt,/var,/data,/mnt,/media with a sub-directory; no '..'.";
    }
}
