using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Monaco.Eng.Characterization;

static class CanonicalJson
{
	public static string Of(JsonNode node)
	{
		using var document = JsonDocument.Parse(node.ToJsonString());
		return Of(document.RootElement);
	}

	public static string Of(JsonElement element) =>
		element.ValueKind switch
		{
			JsonValueKind.Object => Object(element),
			JsonValueKind.Array => Items(element),
			JsonValueKind.String => Quote(element.GetString() ?? ""),
			JsonValueKind.Number => Number(element),
			JsonValueKind.True => "true",
			JsonValueKind.False => "false",
			JsonValueKind.Null => "null",
			_ => throw new InvalidOperationException("Unsupported JSON value.")
		};

	public static string Sha256(JsonNode node) =>
		Sha256(Encoding.UTF8.GetBytes(Of(node)));

	public static string Sha256(byte[] data) =>
		Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

	public static string Sha256(string text) =>
		Sha256(Encoding.UTF8.GetBytes(text));

	public static byte[] Digest(string seed, int ordinal)
	{
		var text = seed + ":" + ordinal.ToString(CultureInfo.InvariantCulture);
		return SHA256.HashData(Encoding.UTF8.GetBytes(text));
	}

	static string Object(JsonElement element)
	{
		var properties = element.EnumerateObject().ToArray();
		System.Array.Sort(properties, (left, right) => string.CompareOrdinal(left.Name, right.Name));
		var builder = new StringBuilder();
		builder.Append('{');
		for (var index = 0; index < properties.Length; index++)
		{
			if (index > 0)
				builder.Append(',');

			builder.Append(Quote(properties[index].Name));
			builder.Append(':');
			builder.Append(Of(properties[index].Value));
		}

		builder.Append('}');
		return builder.ToString();
	}

	static string Items(JsonElement element)
	{
		var builder = new StringBuilder();
		builder.Append('[');
		var first = true;
		foreach (var item in element.EnumerateArray())
		{
			if (!first)
				builder.Append(',');

			first = false;
			builder.Append(Of(item));
		}

		builder.Append(']');
		return builder.ToString();
	}

	static string Number(JsonElement element)
	{
		var raw = element.GetRawText();
		if (raw.IndexOfAny(['.', 'e', 'E']) < 0 && element.TryGetInt64(out var integer))
			return integer.ToString(CultureInfo.InvariantCulture);

		return raw;
	}

	static string Quote(string value)
	{
		var builder = new StringBuilder(value.Length + 2);
		builder.Append('"');
		foreach (var character in value)
		{
			switch (character)
			{
				case '"':
					builder.Append("\\\"");
					break;
				case '\\':
					builder.Append("\\\\");
					break;
				case '\b':
					builder.Append("\\b");
					break;
				case '\f':
					builder.Append("\\f");
					break;
				case '\n':
					builder.Append("\\n");
					break;
				case '\r':
					builder.Append("\\r");
					break;
				case '\t':
					builder.Append("\\t");
					break;
				default:
					if (character < 0x20)
						builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
					else
						builder.Append(character);
					break;
			}
		}

		builder.Append('"');
		return builder.ToString();
	}
}
