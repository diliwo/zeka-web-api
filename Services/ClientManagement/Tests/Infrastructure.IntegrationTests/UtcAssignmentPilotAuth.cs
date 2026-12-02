using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Zeka.Authentication;

namespace Infrastructure.IntegrationTests;

internal sealed class UtcAssignmentPilotAuth : IAsyncDisposable, IJwksDocumentSource
{
    private readonly AuthAssemblyLoadContext context;
    private readonly X509Certificate2 root;
    private readonly X509Certificate2 leaf;
    private readonly IAsyncDisposable fixture;
    private readonly Func<string, HttpClient, Task<string>> signIn;
    private readonly Func<string, Guid> membership;
    private readonly Func<string, Task> revoke;
    private readonly Func<Task> stop;
    private readonly Action<int> setObservationAge;

    private UtcAssignmentPilotAuth(AuthAssemblyLoadContext context, X509Certificate2 root,
        X509Certificate2 leaf, IAsyncDisposable fixture, string assemblyDirectory)
    {
        this.context = context;
        this.root = root;
        this.leaf = leaf;
        this.fixture = fixture;
        Endpoint = Getter<Uri>(nameof(Endpoint));
        Issuer = Getter<string>(nameof(Issuer));
        Audience = Getter<string>(nameof(Audience));

        if (Endpoint.Scheme != "https" || Endpoint.Host != "127.0.0.1" || Endpoint.Port is <= 0 or > 65535)
            throw new InvalidOperationException("The private Auth witness did not publish its admitted loopback HTTPS endpoint.");
        RequireAssembly("AuthAssembly", "AuthManager.Infrastructure.dll");
        RequireAssembly("ProviderAssembly", "Npgsql.dll");
        RequireAssembly("EntityFrameworkAssembly", "Microsoft.EntityFrameworkCore.dll");

        signIn = Bind<Func<string, HttpClient, Task<string>>>("SignInAsync");
        membership = Bind<Func<string, Guid>>("Membership");
        revoke = Bind<Func<string, Task>>("RevokeAsync");
        stop = Bind<Func<Task>>("StopAsync");
        setObservationAge = Bind<Action<int>>("SetObservationAge");

        T Getter<T>(string name) => Bind<Func<T>>("get_" + name)();
        T Bind<T>(string name) where T : Delegate => (fixture.GetType().GetMethod(name)
            ?? throw new InvalidOperationException("The fixed Auth witness contract is missing.")).CreateDelegate<T>(fixture);

        void RequireAssembly(string property, string file)
        {
            var observed = Getter<string>(property);
            var expected = Path.Combine(assemblyDirectory, file);
            if (!string.Equals(observed, expected, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("The Auth witness did not load the expected isolated assembly.");
        }
    }

    internal Uri Endpoint { get; }
    internal string Issuer { get; }
    internal string Audience { get; }

    internal static async Task<UtcAssignmentPilotAuth> StartAsync(UtcAssignmentPilotDatabase database)
    {
        var path = ExactAssemblyPath();
        var context = new AuthAssemblyLoadContext(path);
        var (root, leaf) = CreateCertificates();
        IAsyncDisposable? fixture = null;
        try
        {
            var type = context.LoadFromAssemblyPath(path)
                .GetType("Infrastructure.IntegrationTests.UtcAssignmentPilotAuthHost", throwOnError: true)!;
            var start = type.GetMethod("StartAsync", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<Func<string, Guid, X509Certificate2, Task<IAsyncDisposable>>>();
            fixture = await start(database.AdministratorConnectionString, UtcAssignmentPilotDatabase.Organisation, leaf);
            return new(context, root, leaf, fixture, Path.GetDirectoryName(path)!);
        }
        catch
        {
            try
            {
                if (fixture is not null) await fixture.DisposeAsync();
            }
            finally
            {
                leaf.Dispose();
                root.Dispose();
                context.Unload();
            }
            throw;
        }
    }

    internal async Task<string> SignInAsync(string actor)
    {
        using var http = new HttpClient(CreateHandler(cookies: true), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(10) };
        return await signIn(actor, http);
    }

    internal Guid Membership(string person) => membership(person);
    internal Task RevokeAsync(string person) => revoke(person);
    internal Task StopAsync() => stop();
    internal void SetObservationAge(int seconds) => setObservationAge(seconds);

    internal SocketsHttpHandler CreateHandler(bool cookies = false) => CreateHandler(root, cookies);

    internal static SocketsHttpHandler CreateHandler(X509Certificate2 root, bool cookies = false)
    {
        var chain = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            // The one-hour disposable CA publishes no CRL or OCSP service.
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true
        };
        chain.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        chain.CustomTrustStore.Add(root);
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = cookies,
            UseProxy = false,
            SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = chain }
        };
    }

    public async Task<string> ReadAsync(CancellationToken cancellationToken)
    {
        using var http = new HttpClient(CreateHandler(), disposeHandler: true);
        return await http.GetStringAsync(new Uri(Endpoint, "/.well-known/jwks.json"), cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        try { await fixture.DisposeAsync(); }
        finally
        {
            leaf.Dispose();
            root.Dispose();
            context.Unload();
        }
    }

    private static string ExactAssemblyPath()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = output.Parent?.Name;
        if (configuration is not ("Debug" or "Release"))
            throw new InvalidOperationException("The Client provider test build configuration is unknown.");
        DirectoryInfo? root = output;
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "zeka-web-api.sln")))
            root = root.Parent;
        var path = Path.Combine(root?.FullName ?? throw new InvalidOperationException("Repository root not found."),
            "Services", "AuthManager", "Tests", "Infrastructure.IntegrationTests", "bin", configuration,
            "net8.0", "Infrastructure.IntegrationTests.dll");
        if (!File.Exists(path) || !File.Exists(Path.ChangeExtension(path, ".deps.json")))
            throw new InvalidOperationException("Build the exact Auth integration test assembly in the same configuration.");
        return path;
    }

    internal static (X509Certificate2 Root, X509Certificate2 Leaf) CreateCertificates()
    {
        var now = DateTimeOffset.UtcNow;
        using var rootKey = RSA.Create(2048);
        var ca = new CertificateRequest("CN=Zeka disposable UTC test authority", rootKey, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        ca.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(ca.PublicKey, false));
        var root = ca.CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));

        try
        {
            using var leafKey = RSA.Create(2048);
            var server = new CertificateRequest("CN=127.0.0.1", leafKey, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddIpAddress(IPAddress.Loopback);
            server.CertificateExtensions.Add(names.Build());
            server.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            server.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            server.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            using var certificate = server.Create(root, now.AddMinutes(-1), now.AddMinutes(50), RandomNumberGenerator.GetBytes(16));
            var signed = certificate.CopyWithPrivateKey(leafKey);
            if (!OperatingSystem.IsWindows())
                return (root, signed);

            // Schannel needs a temporary user key handle instead of CopyWithPrivateKey's ephemeral key.
            using (signed)
            {
                var bundle = signed.Export(X509ContentType.Pkcs12);
                try { return (root, new X509Certificate2(bundle, (string?)null, X509KeyStorageFlags.UserKeySet)); }
                finally { CryptographicOperations.ZeroMemory(bundle); }
            }
        }
        catch
        {
            root.Dispose();
            throw;
        }
    }

    private sealed class AuthAssemblyLoadContext(string assemblyPath) : AssemblyLoadContext(isCollectible: true)
    {
        private static readonly HashSet<string> SharedFramework = new(
            new[] { typeof(object).Assembly, typeof(WebApplicationBuilder).Assembly }
                .SelectMany(marker => Directory.EnumerateFiles(Path.GetDirectoryName(marker.Location)!, "*.dll"))
                .Select(path => Path.GetFileNameWithoutExtension(path)),
            StringComparer.OrdinalIgnoreCase);
        private readonly AssemblyDependencyResolver resolver = new(assemblyPath);

        protected override Assembly? Load(AssemblyName name)
        {
            // ASP.NET and its Microsoft.Extensions type signatures come from the runner's shared framework.
            // EF Core, Npgsql and the Auth service assemblies are resolved from Auth's build output.
            if (name.Name is { } simpleName && SharedFramework.Contains(simpleName))
                return Default.LoadFromAssemblyName(name);
            var path = resolver.ResolveAssemblyToPath(name);
            return path is null ? null : LoadFromAssemblyPath(path);
        }
    }
}
