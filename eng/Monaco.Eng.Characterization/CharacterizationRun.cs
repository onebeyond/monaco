namespace Monaco.Eng.Characterization;

public static class CharacterizationRun
{
	public static async Task<int> Main(string[] args)
	{
		try
		{
			return await RunAsync(args, CancellationToken.None);
		}
		catch (OperationCanceledException)
		{
			Console.Error.WriteLine("Characterization canceled.");
			return 1;
		}
		catch (Exception exception)
		{
			Console.Error.WriteLine(exception.Message);
			return 1;
		}
	}

	static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
	{
		if (Has(args, "--validate", out var validatePath))
			return CharacterizationEngine.Validate(await File.ReadAllTextAsync(validatePath, cancellationToken)).Count == 0 ? 0 : 1;

		if (Has(args, "--summarize", out var summaryPath))
		{
			Console.Write(CharacterizationEngine.Summarize(await File.ReadAllTextAsync(summaryPath, cancellationToken)));
			return 0;
		}

		var output = Has(args, "--output", out var outputPath) ? outputPath : CharacterizationEngine.ArtifactFileName;
		var json = await CharacterizeAsync(cancellationToken);
		var errors = CharacterizationEngine.Publish(json, output);
		if (errors.Count > 0)
		{
			foreach (var error in errors)
				Console.Error.WriteLine(error);

			return 1;
		}

		return 0;
	}

	static bool Has(string[] args, string name, out string value)
	{
		var index = Array.IndexOf(args, name);
		if (index >= 0 && index + 1 < args.Length)
		{
			value = args[index + 1];
			return true;
		}

		value = "";
		return false;
	}

	static Task<string> CharacterizeAsync(CancellationToken cancellationToken) =>
		HostedCharacterization.RunAsync(cancellationToken);
}
