using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Monaco.Eng.ReleaseCandidate;
using NuGet.Common;
using NuGet.Packaging;
using NuGet.Packaging.Signing;

namespace Monaco.Eng.SameBitPublish;

public static class Program
{
	public static async Task<int> Main(string[] args)
	{
		try
		{
			return await ExecuteAsync(args);
		}
		catch (Exception exception)
		{
			Console.Error.WriteLine(exception.Message);
			return 1;
		}
	}

	public static async Task<int> ExecuteAsync(string[] args)
	{
		if (args.Length == 0)
			return Fail("Usage: publish | content-hash | manifest-field");

		var command = args[0];
		var flags = Flags(args[1..]);
		return command switch
		{
			"publish" => Publish(flags),
			"content-hash" => await ContentHashAsync(flags),
			"manifest-field" => ManifestField(flags),
			_ => Fail($"Unknown command '{command}'.")
		};
	}

	private static int Publish(Dictionary<string, string> flags)
	{
		if (!int.TryParse(Required(flags, "--attempt"), NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) ||
			!string.Equals(Required(flags, "--attempt"), attempt.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
		{
			Console.WriteLine(ReleaseCandidateEngine.DecisionReject);
			return 1;
		}

		flags.TryGetValue("--content-hash", out var uploaded);
		flags.TryGetValue("--served-content-hash", out var served);
		var decision = ReleaseCandidateEngine.DecidePublicationFromPaths(Required(flags, "--manifest"),
																		 Required(flags, "--directory"),
																		 Required(flags, "--assets"),
																		 Required(flags, "--tag-probe"),
																		 Required(flags, "--run-probe"),
																		 Required(flags, "--tier3-probe"),
																		 Required(flags, "--nuget-probe"),
																		 Required(flags, "--phase"),
																		 attempt,
																		 uploaded,
																		 served);
		Console.WriteLine(decision);
		return decision is ReleaseCandidateEngine.DecisionPush or ReleaseCandidateEngine.DecisionAccepted ? 0 : 1;
	}

	private static async Task<int> ContentHashAsync(Dictionary<string, string> flags)
	{
		var path = Required(flags, "--nupkg");
		var before = await File.ReadAllBytesAsync(path);
		var hash = await HashPackageAsync(before);
		var after = await File.ReadAllBytesAsync(path);
		if (!before.AsSpan().SequenceEqual(after))
			return Fail("Package bytes changed while hashing.");

		Console.WriteLine(hash);
		return 0;
	}

	private static int ManifestField(Dictionary<string, string> flags)
	{
		if (!ReleaseCandidateEngine.TryReadCheckedManifest(File.ReadAllBytes(Required(flags, "--manifest")), out var manifest, out var error))
			return Fail(error.Length == 0 ? "Manifest was rejected." : error);

		var value = Required(flags, "--property") switch
		{
			"schemaVersion" => manifest.SchemaVersion.ToString(CultureInfo.InvariantCulture),
			"commitSha" => manifest.CommitSha,
			"packageId" => manifest.PackageId,
			"packageVersion" => manifest.PackageVersion,
			"nupkgFileName" => manifest.NupkgFileName,
			"nupkgSha256" => manifest.NupkgSha256,
			"githubRunId" => manifest.GithubRunId,
			"githubRunAttempt" => manifest.GithubRunAttempt.ToString(CultureInfo.InvariantCulture),
			"tier3RunId" => manifest.Tier3RunId,
			"tier3RunAttempt" => manifest.Tier3RunAttempt.ToString(CultureInfo.InvariantCulture),
			_ => ""
		};
		if (value.Length == 0)
			return Fail("JSON property is missing.");

		Console.WriteLine(value);
		return 0;
	}

	private static async Task<string> HashPackageAsync(byte[] package)
	{
		var bytes = IsSigned(package) ? package : await SignMemoryCopyAsync(package);
		using var reader = new PackageArchiveReader(new MemoryStream(bytes));
		return reader.GetContentHash(CancellationToken.None);
	}

	private static bool IsSigned(byte[] package)
	{
		using var archive = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
		return archive.GetEntry(".signature.p7s") is not null;
	}

	private static async Task<byte[]> SignMemoryCopyAsync(byte[] package)
	{
		Environment.SetEnvironmentVariable("NUGET_CERT_REVOCATION_MODE", "offline");
		var copy = package.ToArray();
		var output = new OpenMemoryStream();
		using var request = new AuthorSignPackageRequest(EphemeralCertificate(), NuGet.Common.HashAlgorithmName.SHA256);
		request.AllowUntrustedRoot = true;
		using var options = new SigningOptions(new Lazy<Stream>(() => new MemoryStream(copy, writable: false)),
											   new Lazy<Stream>(() => output),
											   overwrite: false,
											   new X509SignatureProvider(null),
											   NullLogger.Instance);
		await SigningUtility.SignAsync(options, request, CancellationToken.None);
		if (!copy.AsSpan().SequenceEqual(package))
			throw new InvalidOperationException("Package bytes changed while hashing.");

		output.Position = 0;
		return output.ToArray();
	}

	private static X509Certificate2 EphemeralCertificate()
	{
		using var rsa = RSA.Create(2048);
		var request = new CertificateRequest(new X500DistinguishedName("CN=Monaco Same-Bit Ephemeral"),
											  rsa,
											  System.Security.Cryptography.HashAlgorithmName.SHA256,
											  RSASignaturePadding.Pkcs1);
		request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
		request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
		var usages = new OidCollection { new Oid("1.3.6.1.5.5.7.3.3") };
		request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, critical: true));
		using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
		return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx, "monaco"), "monaco", X509KeyStorageFlags.Exportable);
	}

	private static Dictionary<string, string> Flags(string[] args)
	{
		var map = new Dictionary<string, string>(StringComparer.Ordinal);
		for (var index = 0; index < args.Length; index++)
		{
			var token = args[index];
			if (!token.StartsWith("--", StringComparison.Ordinal))
				throw new InvalidOperationException($"Unexpected argument '{token}'.");

			if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
			{
				map.Add(token, "");
				continue;
			}

			map.Add(token, args[++index]);
		}

		return map;
	}

	private static string Required(Dictionary<string, string> flags, string name) =>
		flags.TryGetValue(name, out var value)
			? value
			: throw new InvalidOperationException($"Missing {name}.");

	private static int Fail(string message)
	{
		Console.Error.WriteLine(message);
		return 1;
	}

	private sealed class OpenMemoryStream : MemoryStream
	{
		protected override void Dispose(bool disposing)
		{
		}
	}
}
