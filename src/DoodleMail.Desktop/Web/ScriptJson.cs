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
		internal static string Quote (string? text)
		{
			return JsonSerializer.Serialize (text, Default.String);
		}

		/// <summary>
		/// Encodes null, a string, a Boolean or a number as a JavaScript literal.
		/// </summary>
		/// <exception cref="NotSupportedException">
		/// <paramref name="value"/> has another type.
		/// </exception>
		internal static string Value (object? value)
		{
			return JsonSerializer.Serialize (value, Default.Object);
		}

		/// <summary>
		/// Gets the generated metadata for a script result type.
		/// </summary>
		/// <exception cref="NotSupportedException">
		/// <typeparamref name="T"/> is not listed on this context.
		/// </exception>
		internal static JsonTypeInfo<T> TypeInfo<T> ()
		{
			return (JsonTypeInfo<T>) Default.Options.GetTypeInfo (typeof (T));
		}
	}
}
