
using System.Text;
using System.Xml;

namespace CourtyardCore.Config;

public class CoreDnsConfig
{
    public List<string> ExtraSuffixes { get; set; } = [];
    public bool ContainerFallbackEnabled { get; set; } = true;
    public List<string> ContainerFallbackServers { get; set; } = ["8.8.8.8", "8.8.4.4"];
}

public class CoreDockerConfig
{
    public string DockerHost { get; set; } = "unix:///var/run/docker.sock";
    public string DockerConfigPath { get; set; } = "";
    public string LogMaxSize { get; set; } = "10m";
    public string LogMaxFile { get; set; } = "3";
    public string ResourceNamespace { get; set; } = "";
    public string HostOverride { get; set; } = "";
    public string Network { get; set; } = "";
    public TimeSpan ApiTimeout { get; set; } = XmlConvert.ToTimeSpan("PT5M");
}

public class CoreInitHooksConfig
{
    public string Dir { get; set; } = "";
    public string ShellExecutable { get; set; } = "/bin/sh";
    public long TimeoutSeconds { get; set; } = 30;
    public long ShutdownGracePeriodSeconds { get; set; } = 2;
}

public class CoreJacksonConfig
{
    public int MaxstringLength { get; set; } = 100000000;
}

public class CoreStorageConfig
{
    public string Mode { get; set; } = "memory";
    public string PersistentPath { get; set; } = "./data";
    public string HostPersistentPath { get; set; } = "";
    public bool PruneVolumesOnDelete { get; set; } = false;
    public CoreStorageMemory Memory { get; set; } = new();
    public CoreStorageWal Wal { get; set; } = new();
    public CoreStorageHybrid Hybrid { get; set; } = new();

    public class CoreStorageMemory
    {
        public bool LoadOnStart { get; set; } = false;
    }

    public class CoreStorageWal
    {
        public long CompactionIntervalMs { get; set; } = 30000;
    }

    public class CoreStorageHybrid
    {
        public TimeSpan FlushInterval { get; set; } = XmlConvert.ToTimeSpan("PT5S");
    }
}

public class CoreTlsConfig
{
    public bool Enabled { get; set; } = false;
    public string CertPath { get; set; } = "";
    public string KeyPath { get; set; } = "";
    public bool SelfSigned { get; set; } = true;
    public int HttpsPort { get; set; } = 443;
}

public class FlociCoreConfig
{
    public int Port { get; set; } = 0;
    public string Hostname { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public CoreStorageConfig Storage { get; set; } = new();
    public CoreDnsConfig Dns { get; set; } = new();
    public CoreTlsConfig Tls { get; set; } = new();
    public CoreDockerConfig Docker { get; set; } = new();
    public CoreInitHooksConfig InitHooks { get; set; } = new();
    public CoreJacksonConfig Jackson { get; set; } = new();
}


public sealed class PreCdiConfig
{
    private readonly string prefix;
    private readonly string envPrefix;
    private readonly Func<string, string?> environment;

    PreCdiConfig(Func<string, string?> environment)
    {
        this.prefix = ".";
        this.envPrefix = "";
        this.environment = environment;
    }
    public static PreCdiConfig Current()
    {
        return new PreCdiConfig(Environment.GetEnvironmentVariable);
    }

    public string Get(string key)
    {
        string name = prefix + key;
        var source = EnvironmentSource();
        return source(name) ?? "";
    }

    public string Get(string key, string defaultValue)
    {
        var v = Get(key);
        if (string.IsNullOrEmpty(v))
        {
            return defaultValue;
        }
        return v;
    }

    public string Name(string key)
    {
        return prefix + key;
    }

    private Func<string, string?> EnvironmentSource()
    {
        return name => environment(envPrefix + EnvironmentName(name.Substring(prefix.Length)));
    }

    public static string EnvironmentName(string name)
    {
        var result = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c))
            {
                result.Append(c);
            }
            else
            {
                result.Append('_');
            }
        }
        return result.ToString().ToUpper();
    }
}