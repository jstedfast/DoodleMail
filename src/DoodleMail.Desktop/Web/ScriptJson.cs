// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace DoodleMail.Desktop.Web {
	/// <summary>
	/// Generates the serialization code for values exchanged with page scripts, so it works without runtime reflection.
	/// </summary>
	/// <remarks>
	/// Names keep their .NET spelling, as the pages expect. <see cref="HtmlView.EvaluateAsync{T}"/> results and
	/// <see cref="Value"/> arguments are limited to the types listed here.
	/// </remarks>
	[JsonSerializable (typeof (object))]
	[JsonSerializable (typeof (string))]
	[JsonSerializable (typeof (bool))]
	[JsonSerializable (typeof (int))]
	[JsonSerializable (typeof (double))]
	[JsonSerializable (typeof (JsonNode))]
	[JsonSerializable (typeof (ComposerWindow.EmojiEntry[]))]
	internal sealed partial class ScriptJson : JsonSerializerContext
	{
		/// <summary>
		/// Encodes a string as a JavaScript string literal.
		/// </summary>
		/// <param name="text">Text to include in a script, or null for a missing value.</param>
		/// <returns>The escaped text including its surrounding quotes, or the unquoted literal <c>null</c>.</returns>
		internal static string Quote (string? text)
		{
			return JsonSerializer.Serialize (text, Default.String);
		}

		/// <summary>
		/// Encodes a value using the script bridge's generated JSON metadata.
		/// </summary>
		/// <param name="value">A supported value to pass to a page script, or null.</param>
		/// <returns>A JSON literal suitable for use as a JavaScript argument without additional quoting.</returns>
		/// <exception cref="NotSupportedException">
		/// No serialization metadata is available for the runtime type of <paramref name="value"/>.
		/// </exception>
		internal static string Value (object? value)
		{
			return JsonSerializer.Serialize (value, Default.Object);
		}

		/// <summary>
		/// Gets the generated metadata for a script result type.
		/// </summary>
		/// <typeparam name="T">The .NET type expected from the page script.</typeparam>
		/// <returns>The serialization metadata used to decode the result as <typeparamref name="T"/>.</returns>
		/// <exception cref="NotSupportedException">
		/// <typeparamref name="T"/> is not listed on this context.
		/// </exception>
		internal static JsonTypeInfo<T> TypeInfo<T> ()
		{
			return (JsonTypeInfo<T>) Default.Options.GetTypeInfo (typeof (T));
		}
	}
}
