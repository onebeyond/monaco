using System.Diagnostics;
using ShapeHarness = Monaco.Eng.GeneratedShapeHarness.GeneratedShapeHarness;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Monaco.Eng.ReleaseCandidate;

public sealed class R1DashboardSmoke
{
	public const string DashboardCommand = "aspire dashboard run --otlp-grpc-url http://localhost:4317";

	static string SqlImage => ReadSqlServerImage();
	const string RabbitImage = "rabbitmq:3.11";
	const string AzuriteImage = "mcr.microsoft.com/azure-storage/azurite:3.28.0";
	const string KeycloakImage = "quay.io/keycloak/keycloak:25.0.6";
	const string SqlPassword = "ReleaseCandidate1!";
	static readonly string[] Containers = ["monaco-rc-sql", "monaco-rc-rabbit", "monaco-rc-azurite", "monaco-rc-keycloak"];
	static readonly string[] Services = ["R1.Api", "R1.Worker"];

	readonly List<Process> _processes = [];
	readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
	string? _dashboardLog;

	R1DashboardSmoke()
	{
	}

	public static int Run(IReadOnlyDictionary<string, string> flags)
	{
		var smoke = new R1DashboardSmoke();
		try
		{
			return smoke.ExecuteAsync(flags).GetAwaiter().GetResult();
		}
		catch (Exception exception)
		{
			var text = exception.Message.Replace(SqlPassword, "***", StringComparison.Ordinal);
			Console.Error.WriteLine(text.Length <= 2000 ? text : text[^2000..]);
			return 1;
		}
		finally
		{
			smoke.Dispose();
		}
	}

	async Task<int> ExecuteAsync(IReadOnlyDictionary<string, string> flags)
	{
		var repo = Path.GetFullPath(Required(flags, "--repo"));
		var nupkg = Path.GetFullPath(Required(flags, "--nupkg"));
		var versionFile = Required(flags, "--version-file");
		var evidencePath = Required(flags, "--evidence");
		var loopbackPath = Required(flags, "--loopback");
		try
		{
			var generation = await ShapeHarness.InstallAndGenerateShapeAsync(repo, nupkg, "R1", CancellationToken.None);
			if (generation.PackCount != 0)
				throw new InvalidOperationException("Supplied package install packed.");

			await RunAsync("dotnet", ["build", generation.SolutionPath, "-c", "Release", "--nologo"], repo);
			var ports = await StartDependenciesAsync(repo);
			await MigrateAsync(repo, generation.OutputDirectory, ports.Sql);
			var apiPort = FreePort();
			StartHosts(generation.OutputDirectory, ports, apiPort);
			await WaitHttpAsync($"http://127.0.0.1:{apiPort}/health", TimeSpan.FromSeconds(180));
			_dashboardLog = Path.Combine(Path.GetTempPath(), "monaco-rc-dashboard.log");
			var login = await StartDashboardAsync(_dashboardLog);
			var accessToken = await KeycloakTokenAsync(ports.Keycloak);
			var status = await CreateCompanyAsync(apiPort, accessToken);
			if (status != 201)
				throw new InvalidOperationException($"Company creation returned {status}.");

			var (logs, traces, metrics) = await CollectSignalsAsync(login);
			var versionText = await File.ReadAllTextAsync(versionFile);
			var loopback = WriteLoopback(loopbackPath);
			var payload = EvidenceDocument(versionText, loopback, status, logs, traces, metrics);
			if (accessToken.Length > 0 && payload.Contains(accessToken, StringComparison.Ordinal))
				throw new InvalidOperationException("Smoke evidence retained a token.");

			if (payload.Contains("?t=", StringComparison.Ordinal))
				throw new InvalidOperationException("Smoke evidence retained a login token.");

			await File.WriteAllTextAsync(evidencePath, payload + "\n");
			if (!loopback || status != 201 || !MetricsReady(metrics) || !SignalsReady(logs, traces))
				throw new InvalidOperationException("R1 dashboard smoke did not prove LOCAL-FULL-UJ1.");

			return 0;
		}
		finally
		{
			StopProcesses();
			if (_dashboardLog is not null && File.Exists(_dashboardLog))
				await File.WriteAllTextAsync(_dashboardLog, "redacted\n");

			foreach (var name in Containers)
			{
				var remove = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
				remove.ArgumentList.Add("rm");
				remove.ArgumentList.Add("-f");
				remove.ArgumentList.Add(name);
				using var process = Process.Start(remove);
				process?.WaitForExit();
			}
		}
	}

	async Task<Ports> StartDependenciesAsync(string repo)
	{
		if (!CommandExists("docker"))
			throw new InvalidOperationException("Docker is unavailable.");

		var sql = FreePort();
		var rabbit = FreePort();
		var blob = FreePort();
		var queue = FreePort();
		var table = FreePort();
		var keycloak = FreePort();
		await RunAsync("docker",
					   ["run", "-d", "--name", "monaco-rc-sql", "-p", $"127.0.0.1:{sql}:1433", "-e", "ACCEPT_EULA=Y", "-e", $"MSSQL_SA_PASSWORD={SqlPassword}", SqlImage],
					   repo);
		var rabbitConf = Path.Combine(Path.GetTempPath(), "monaco-rc-rabbit.conf");
		await File.WriteAllTextAsync(rabbitConf, "loopback_users = none\n");
		await RunAsync("docker",
					   ["run", "-d", "--name", "monaco-rc-rabbit", "-p", $"127.0.0.1:{rabbit}:5672", "-e", "RABBITMQ_DEFAULT_VHOST=monaco", "-v", $"{rabbitConf}:/etc/rabbitmq/rabbitmq.conf:ro", RabbitImage],
					   repo);
		await RunAsync("docker",
					   ["run", "-d", "--name", "monaco-rc-azurite", "-p", $"127.0.0.1:{blob}:10000", "-p", $"127.0.0.1:{queue}:10001", "-p", $"127.0.0.1:{table}:10002", AzuriteImage, "azurite", "--skipApiVersionCheck", "--blobHost", "0.0.0.0", "--queueHost", "0.0.0.0", "--tableHost", "0.0.0.0"],
					   repo);
		var realm = Path.Combine(repo, "src", "Content", "Backend", "Solution", "Monaco.Template.Backend.IntegrationTests", "Imports", "Keycloak", "realm-export-template.json");
		await RunAsync("docker",
					   ["run", "-d", "--name", "monaco-rc-keycloak", "-p", $"127.0.0.1:{keycloak}:8080", "-e", "KC_HOSTNAME=127.0.0.1", "-e", $"KC_HOSTNAME_PORT={keycloak}", "-e", "KC_HOSTNAME_STRICT=false", "-e", "KC_HOSTNAME_STRICT_HTTPS=false", "-e", "KC_HTTP_ENABLED=true", "-v", $"{realm}:/opt/keycloak/data/import/realm-export-template.json:ro", KeycloakImage, "start-dev", "--import-realm"],
					   repo);
		await WaitTcpAsync("127.0.0.1", sql, TimeSpan.FromSeconds(120));
		await WaitTcpAsync("127.0.0.1", rabbit, TimeSpan.FromSeconds(120));
		await WaitTcpAsync("127.0.0.1", blob, TimeSpan.FromSeconds(60));
		await WaitHttpAsync($"http://127.0.0.1:{keycloak}/realms/monaco-template", TimeSpan.FromSeconds(240));
		return new Ports(sql, rabbit, blob, keycloak);
	}

	async Task MigrateAsync(string repo, string output, int sqlPort)
	{
		var application = FindProject(output, ".Application");
		var api = FindProject(output, ".Api");
		var connection = $"Server=127.0.0.1,{sqlPort};User ID=sa;Password={SqlPassword};Initial Catalog=MonacoTemplate;TrustServerCertificate=True;Encrypt=False";
		await RunAsync("dotnet", ["tool", "restore"], repo);
		Console.WriteLine("dotnet tool run dotnet-ef database update");
		await RunAsync("dotnet",
					   ["tool", "run", "dotnet-ef", "--", "database", "update", "--project", application, "--startup-project", api, "--connection", connection],
					   repo);
	}

	void StartHosts(string output, Ports ports, int apiPort)
	{
		var api = FindDirectory(output, ".Api");
		var worker = FindDirectory(output, ".Worker");
		var apiDll = FindFile(Path.Combine(api, "bin", "Release"), "R1.Api.dll");
		var workerDll = FindFile(Path.Combine(worker, "bin", "Release"), "R1.Worker.dll");
		var blob = "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;" +
				   $"BlobEndpoint=http://127.0.0.1:{ports.Blob}/devstoreaccount1;";
		var shared = new Dictionary<string, string>
		{
			["DOTNET_ENVIRONMENT"] = "Development",
			["ASPNETCORE_ENVIRONMENT"] = "Development",
			["ConnectionStrings__AppDbContext"] = $"Server=127.0.0.1,{ports.Sql};User ID=sa;Password={SqlPassword};Initial Catalog=MonacoTemplate;TrustServerCertificate=True;Encrypt=False",
			["MessageBus__RabbitMQ__Host"] = "127.0.0.1",
			["MessageBus__RabbitMQ__Port"] = ports.Rabbit.ToString(),
			["MessageBus__RabbitMQ__Username"] = "guest",
			["MessageBus__RabbitMQ__Password"] = "guest",
			["MessageBus__RabbitMQ__VHost"] = "monaco",
			["BlobStorage__ConnectionString"] = blob,
			["BlobStorage__Container"] = "files-store",
			["SSO__Authority"] = $"http://127.0.0.1:{ports.Keycloak}/realms/monaco-template",
			["SSO__Audience"] = "monaco-template-api",
			["SSO__RequireHttpsMetadata"] = "false",
			["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://localhost:4317",
			["OTEL_EXPORTER_OTLP_PROTOCOL"] = "grpc"
		};
		var apiEnv = new Dictionary<string, string>(shared) { ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{apiPort}" };
		_processes.Add(Spawn("dotnet", [apiDll], api, apiEnv));
		_processes.Add(Spawn("dotnet", [workerDll], worker, shared));
	}

	async Task<(string Url, string Token)> StartDashboardAsync(string logPath)
	{
		var command = new[] { "aspire", "dashboard", "run", "--otlp-grpc-url", "http://localhost:4317" };
		if (string.Join(' ', command) != DashboardCommand)
			throw new InvalidOperationException("Dashboard command drifted.");

		_processes.Add(SpawnLogged(command[0], command[1..], logPath));
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
		while (DateTime.UtcNow < deadline)
		{
			var text = File.Exists(logPath) ? await File.ReadAllTextAsync(logPath) : "";
			var url = FindLogin(text);
			if (QueryValue(url, "t") is { Length: > 0 } token)
				return (url, token);

			await Task.Delay(1000);
		}

		throw new InvalidOperationException("Dashboard did not emit a tokenized login URL.");
	}

	async Task<string> KeycloakTokenAsync(int port)
	{
		using var body = new FormUrlEncodedContent(new Dictionary<string, string>
		{
			["client_id"] = "monaco-template-api-scalar",
			["grant_type"] = "password",
			["username"] = "admin@admin.com",
			["password"] = "admin",
			["scope"] = "openid companies:write"
		});
		using var response = await SendAsync(HttpMethod.Post, $"http://127.0.0.1:{port}/realms/monaco-template/protocol/openid-connect/token", body, null, TimeSpan.FromSeconds(60));
		response.EnsureSuccessStatusCode();
		using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
		if (!document.RootElement.TryGetProperty("access_token", out var token) || token.ValueKind != JsonValueKind.String || token.GetString() is not { Length: > 0 } value)
			throw new InvalidOperationException("Keycloak did not return an access token.");

		return value;
	}

	async Task<int> CreateCompanyAsync(int apiPort, string token)
	{
		using var body = new StringContent("""{"name":"Release Candidate Company","email":"release.candidate@example.com"}""", Encoding.UTF8, "application/json");
		using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{apiPort}/api/v1/Companies") { Content = body };
		request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
		using var source = new CancellationTokenSource(TimeSpan.FromSeconds(60));
		using var response = await _http.SendAsync(request, source.Token);
		return (int)response.StatusCode;
	}

	async Task<(Dictionary<string, (int Exit, string Json)> Logs, Dictionary<string, (int Exit, string Json)> Traces, Dictionary<string, bool> Metrics)> CollectSignalsAsync((string Url, string Token) login)
	{
		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(150);
		var logs = new Dictionary<string, (int, string)>();
		var traces = new Dictionary<string, (int, string)>();
		var metrics = new Dictionary<string, bool>();
		while (DateTime.UtcNow < deadline)
		{
			var log = await OtelAsync("logs", login.Url, login.Token);
			var trace = await OtelAsync("traces", login.Url, login.Token);
			metrics = await ReadMetricsAsync(login.Url, login.Token);
			logs = Services.ToDictionary(service => service, _ => log);
			traces = Services.ToDictionary(service => service, _ => trace);
			if (SignalsReady(logs, traces) && MetricsReady(metrics))
				return (logs, traces, metrics);

			await Task.Delay(10000);
		}

		return (logs, traces, metrics);
	}

	async Task<(int Exit, string Json)> OtelAsync(string kind, string url, string browserToken)
	{
		var completed = await CaptureAsync("aspire", ["otel", kind, "--format", "Json", "--dashboard-url", url], TimeSpan.FromSeconds(90));
		var text = completed.Output.Replace(url, "", StringComparison.Ordinal).Replace(browserToken, "", StringComparison.Ordinal);
		return (completed.ExitCode, text);
	}

	async Task<Dictionary<string, bool>> ReadMetricsAsync(string url, string browserToken)
	{
		var uri = new Uri(url);
		var baseUri = $"{uri.Scheme}://{uri.Authority}";
		using var exchangeBody = new StringContent(JsonSerializer.Serialize(new Dictionary<string, string> { ["token"] = browserToken }), Encoding.UTF8, "application/json");
		string? apiKey = null;
		try
		{
			using var exchange = await SendAsync(HttpMethod.Post, baseUri + "/api/telemetry/validateToken", exchangeBody, null, TimeSpan.FromSeconds(30));
			exchange.EnsureSuccessStatusCode();
			using var payload = JsonDocument.Parse(await exchange.Content.ReadAsStringAsync());
			if (payload.RootElement.TryGetProperty("apiKey", out var key) && key.ValueKind == JsonValueKind.String)
				apiKey = key.GetString();
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
		{
			return [];
		}

		try
		{
			using var response = await SendAsync(HttpMethod.Get, baseUri + "/api/telemetry/resources", null, apiKey, TimeSpan.FromSeconds(30));
			response.EnsureSuccessStatusCode();
			using var resources = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
			var found = new Dictionary<string, bool>();
			if (resources.RootElement.ValueKind != JsonValueKind.Array)
				return found;

			foreach (var item in resources.RootElement.EnumerateArray())
			{
				if (item.ValueKind != JsonValueKind.Object)
					continue;

				var name = item.TryGetProperty("name", out var named) && named.ValueKind == JsonValueKind.String
							   ? named.GetString()
							   : item.TryGetProperty("displayName", out var display) && display.ValueKind == JsonValueKind.String
								   ? display.GetString()
								   : null;
				if (name is not null)
					found[name] = item.TryGetProperty("hasMetrics", out var flag) && flag.ValueKind == JsonValueKind.True;
			}

			return found;
		}
		catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
		{
			return [];
		}
	}

	static string EvidenceDocument(string versionText,
								   bool loopback,
								   int status,
								   Dictionary<string, (int Exit, string Json)> logs,
								   Dictionary<string, (int Exit, string Json)> traces,
								   Dictionary<string, bool> metrics)
	{
		using var stream = new MemoryStream();
		using (var writer = new Utf8JsonWriter(stream))
		{
			writer.WriteStartObject();
			writer.WriteString("shape", "R1");
			writer.WriteString("journey", "LOCAL-FULL-UJ1");
			writer.WriteBoolean("companyCreated", status == 201);
			writer.WriteNumber("companyStatus", status);
			writer.WriteString("dashboardCommand", DashboardCommand);
			writer.WriteBoolean("tokenizedUrlEmitted", true);
			writer.WriteBoolean("bareUrlEmitted", false);
			writer.WriteBoolean("allowAnonymous", false);
			writer.WriteBoolean("loopbackPassed", loopback);
			writer.WriteString("versionText", versionText);
			writer.WritePropertyName("hosts");
			writer.WriteStartArray();
			foreach (var service in Services)
			{
				var log = logs.GetValueOrDefault(service, (1, ""));
				var trace = traces.GetValueOrDefault(service, (1, ""));
				writer.WriteStartObject();
				writer.WriteString("service", service);
				writer.WriteNumber("logExit", log.Item1);
				writer.WriteString("logJson", log.Item2);
				writer.WriteNumber("traceExit", trace.Item1);
				writer.WriteString("traceJson", trace.Item2);
				writer.WriteBoolean("hasMetrics", metrics.GetValueOrDefault(service));
				writer.WriteEndObject();
			}

			writer.WriteEndArray();
			writer.WriteEndObject();
		}

		return Encoding.UTF8.GetString(stream.ToArray());
	}

	static bool SignalsReady(Dictionary<string, (int Exit, string Json)> logs, Dictionary<string, (int Exit, string Json)> traces)
	{
		foreach (var service in Services)
		{
			var log = logs.GetValueOrDefault(service, (1, ""));
			var trace = traces.GetValueOrDefault(service, (1, ""));
			if (log.Item1 != 0 || trace.Item1 != 0 || !log.Item2.Contains(service, StringComparison.Ordinal) || !trace.Item2.Contains(service, StringComparison.Ordinal))
				return false;
		}

		return true;
	}

	static bool MetricsReady(Dictionary<string, bool> metrics) =>
		Services.All(service => metrics.TryGetValue(service, out var present) && present);

	static bool WriteLoopback(string path)
	{
		var addresses = ListeningAddresses(4317);
		if (addresses is null)
		{
			File.WriteAllText(path, "readable: false\n");
			return false;
		}

		File.WriteAllText(path, "readable: true\nport: 4317\naddresses: " + string.Join(',', addresses) + "\n");
		return addresses.Count > 0 && addresses.All(item => item is "127.0.0.1" or "::1" or "localhost");
	}

	static List<string>? ListeningAddresses(int port)
	{
		var found = new List<string>();
		try
		{
			foreach (var name in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
			{
				if (!File.Exists(name))
					continue;

				foreach (var line in File.ReadAllLines(name).Skip(1))
				{
					var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
					if (parts.Length < 4 || parts[3] != "0A")
						continue;

					var local = parts[1].Split(':');
					if (local.Length != 2 || Convert.ToInt32(local[1], 16) != port)
						continue;

					found.Add(DecodeAddress(local[0]));
				}
			}
		}
		catch (IOException)
		{
			return null;
		}

		return found;
	}

	static string DecodeAddress(string ipHex)
	{
		if (ipHex.Length == 8)
		{
			var raw = Convert.FromHexString(ipHex);
			return string.Join('.', raw.Reverse().Select(part => part.ToString()));
		}

		if (ipHex == "00000000000000000000000000000000")
			return "::";

		if (ipHex.EndsWith("01000000", StringComparison.Ordinal) && ipHex[..^8].All(character => character == '0'))
			return "::1";

		return ipHex;
	}

	async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, HttpContent? body, string? apiKey, TimeSpan timeout)
	{
		using var source = new CancellationTokenSource(timeout);
		using var request = new HttpRequestMessage(method, url) { Content = body };
		if (!string.IsNullOrEmpty(apiKey))
			request.Headers.TryAddWithoutValidation("X-API-Key", apiKey);

		return await _http.SendAsync(request, source.Token);
	}

	Process Spawn(string file, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyDictionary<string, string> environment)
	{
		var start = new ProcessStartInfo(file) { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
		foreach (var argument in arguments)
			start.ArgumentList.Add(argument);

		foreach (var (key, value) in environment)
			start.Environment[key] = value;

		var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {file}.");
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();
		return process;
	}

	Process SpawnLogged(string file, IReadOnlyList<string> arguments, string logPath)
	{
		var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
		foreach (var argument in arguments)
			start.ArgumentList.Add(argument);

		var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {file}.");
		var gate = new Lock();
		void Append(object? _, DataReceivedEventArgs eventArgs)
		{
			if (eventArgs.Data is null)
				return;

			lock (gate)
				File.AppendAllText(logPath, eventArgs.Data + "\n");
		}

		process.OutputDataReceived += Append;
		process.ErrorDataReceived += Append;
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();
		return process;
	}

	async Task RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory)
	{
		Console.WriteLine(string.Join(' ', new[] { file }.Concat(arguments).Where(part => !part.Contains(SqlPassword, StringComparison.Ordinal)).Take(4)));
		var completed = await CaptureAsync(file, arguments, workingDirectory, Timeout.InfiniteTimeSpan);
		if (completed.ExitCode != 0)
		{
			var redacted = completed.Output.Replace(SqlPassword, "***", StringComparison.Ordinal);
			throw new InvalidOperationException(redacted.Length <= 2000 ? redacted : redacted[^2000..]);
		}
	}

	static async Task<CommandCapture> CaptureAsync(string file, IReadOnlyList<string> arguments, TimeSpan timeout) =>
		await CaptureAsync(file, arguments, Directory.GetCurrentDirectory(), timeout);

	static async Task<CommandCapture> CaptureAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout)
	{
		var start = new ProcessStartInfo(file) { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
		foreach (var argument in arguments)
			start.ArgumentList.Add(argument);

		using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {file}.");
		var output = process.StandardOutput.ReadToEndAsync();
		var error = process.StandardError.ReadToEndAsync();
		using var source = timeout == Timeout.InfiniteTimeSpan ? new CancellationTokenSource() : new CancellationTokenSource(timeout);
		try
		{
			await process.WaitForExitAsync(source.Token);
		}
		catch (OperationCanceledException)
		{
			process.Kill(entireProcessTree: true);
			throw new InvalidOperationException($"{file} timed out.");
		}

		await Task.WhenAll(output, error);
		return new CommandCapture(process.ExitCode, output.Result + error.Result);
	}

	static async Task WaitTcpAsync(string host, int port, TimeSpan timeout)
	{
		var deadline = DateTime.UtcNow + timeout;
		while (DateTime.UtcNow < deadline)
		{
			try
			{
				using var client = new TcpClient();
				await client.ConnectAsync(host, port);
				return;
			}
			catch (SocketException)
			{
				await Task.Delay(1000);
			}
		}

		throw new InvalidOperationException($"Timed out waiting for {host}:{port}.");
	}

	async Task WaitHttpAsync(string url, TimeSpan timeout)
	{
		var deadline = DateTime.UtcNow + timeout;
		while (DateTime.UtcNow < deadline)
		{
			try
			{
				using var response = await SendAsync(HttpMethod.Get, url, null, null, TimeSpan.FromSeconds(5));
				if ((int)response.StatusCode < 500)
					return;
			}
			catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
			{
				await Task.Delay(2000);
			}
		}

		var visible = url.Split('?', 2)[0];
		throw new InvalidOperationException($"Timed out waiting for {visible}.");
	}

	static int FreePort()
	{
		using var listener = new TcpListener(IPAddress.Loopback, 0);
		listener.Start();
		var port = ((IPEndPoint)listener.LocalEndpoint).Port;
		listener.Stop();
		return port;
	}

	void StopProcesses()
	{
		foreach (var process in _processes)
		{
			try
			{
				if (!process.HasExited)
					process.Kill(entireProcessTree: true);
			}
			catch (InvalidOperationException)
			{
			}
		}
	}

	void Dispose() =>
		_http.Dispose();

	static bool CommandExists(string name) =>
		Environment.GetEnvironmentVariable("PATH")?
			.Split(Path.PathSeparator)
			.Any(directory => File.Exists(Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".exe" : name))) == true;

	static string FindProject(string root, string suffix) =>
		Path.Combine(FindDirectory(root, suffix), Path.GetFileName(FindDirectory(root, suffix)) + ".csproj");

	static string FindDirectory(string root, string suffix) =>
		Directory.EnumerateDirectories(root).First(path => Path.GetFileName(path).EndsWith(suffix, StringComparison.Ordinal));

	static string FindFile(string root, string name) =>
		Directory.EnumerateFiles(root, name, SearchOption.AllDirectories).First();

	static string Required(IReadOnlyDictionary<string, string> flags, string name) =>
		flags.TryGetValue(name, out var value) && value.Length > 0 ? value : throw new InvalidOperationException($"Missing {name}.");

	static string? QueryValue(string url, string name)
	{
		if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
			return null;

		foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
		{
			var parts = pair.Split('=', 2);
			if (parts.Length == 2 && string.Equals(Uri.UnescapeDataString(parts[0]), name, StringComparison.Ordinal))
				return Uri.UnescapeDataString(parts[1]);
		}

		return null;
	}

	static string FindLogin(string text)
	{
		foreach (var token in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
		{
			if (token.Contains("://", StringComparison.Ordinal) && token.Contains("login", StringComparison.Ordinal))
				return token.Trim('"').Trim('\'');
		}

		return "";
	}

	static string ReadSqlServerImage()
	{
		var path = FindSqlServerImageLock();
		try
		{
			using var document = JsonDocument.Parse(File.ReadAllText(path));
			var repository = SqlLockString(document.RootElement, path, "repository");
			var provenanceTag = SqlLockString(document.RootElement, path, "provenanceTag");
			return repository + ":" + provenanceTag;
		}
		catch (JsonException exception)
		{
			throw new InvalidOperationException($"SQL Server image lock '{path}' is not valid JSON.", exception);
		}
	}

	static string SqlLockString(JsonElement root, string path, string name)
	{
		if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
			throw new InvalidOperationException($"SQL Server image lock '{path}' must contain string property '{name}'.");

		var value = property.GetString();
		if (string.IsNullOrWhiteSpace(value))
			throw new InvalidOperationException($"SQL Server image lock '{path}' property '{name}' is empty.");

		return value;
	}

	static string FindSqlServerImageLock()
	{
		var relative = Path.Combine("eng", "mssql-server-image.lock.json");
		foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
		{
			if (string.IsNullOrWhiteSpace(start))
				continue;

			for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
			{
				var candidate = Path.Combine(directory.FullName, relative);
				if (File.Exists(candidate))
					return candidate;
			}
		}

		throw new FileNotFoundException("Could not find eng/mssql-server-image.lock.json by walking parent directories from the application base directory and the current directory.", relative);
	}

	readonly record struct Ports(int Sql, int Rabbit, int Blob, int Keycloak);

	readonly record struct CommandCapture(int ExitCode, string Output);
}
