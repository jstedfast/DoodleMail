// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VCardKit {
	/// <summary>
	/// Writes UTF-8 vCard 3.0 and 4.0 contact cards.
	/// </summary>
	public static class VCardWriter
	{
		static readonly UTF8Encoding Utf8 = new UTF8Encoding (false, true);

		/// <summary>
		/// Writes the cards in enumeration order, folding content lines at Unicode scalar boundaries.
		/// </summary>
		/// <remarks>
		/// All cards are serialized before the first write to the destination. Cancellation during
		/// the final copy can leave partial output. The destination is left open.
		/// </remarks>
		/// <param name="destination">The writable stream that receives the cards.</param>
		/// <param name="cards">The cards to export.</param>
		/// <param name="version">The output format, or null to retain each card's version.</param>
		/// <param name="cancellationToken">Cancels serialization or copying between synchronous writes.</param>
		/// <exception cref="NotSupportedException">
		/// The requested version or a conversion is not supported.
		/// </exception>
		/// <exception cref="FormatException">
		/// A property cannot be serialized as valid vCard content.
		/// </exception>
		public static void Write (Stream destination, IEnumerable<VCard> cards, VCardVersion? version = null, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (destination);
			ArgumentNullException.ThrowIfNull (cards);

			cancellationToken.ThrowIfCancellationRequested ();

			if (version.HasValue)
				CheckVersion (version.Value);

			using var buffer = new MemoryStream ();
			foreach (var card in cards)
				WriteCard (buffer, card, version ?? card.Version, 0, cancellationToken);

			var bytes = buffer.GetBuffer ();
			int length = checked ((int) buffer.Length);
			int offset = 0;

			while (offset < length) {
				cancellationToken.ThrowIfCancellationRequested ();

				int count = Math.Min (81920, length - offset);
				destination.Write (bytes, offset, count);
				offset += count;
			}

			cancellationToken.ThrowIfCancellationRequested ();
		}

		static void CheckVersion (VCardVersion version)
		{
			if (version is not (VCardVersion.V3_0 or VCardVersion.V4_0))
				throw new NotSupportedException ("Only vCard 3.0 and 4.0 can be written.");
		}

		static void WriteCard (Stream stream, VCard card, VCardVersion target, int depth, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			CheckVersion (target);

			if (depth > 16)
				throw new FormatException ("Too many nested AGENT cards.");

			if (!card.Properties.Any (p => p.Name == "FN"))
				throw new FormatException ("A vCard must have a formatted name (FN).");

			WriteLine (stream, "BEGIN:VCARD", cancellationToken);
			WriteLine (stream, target == VCardVersion.V4_0 ? "VERSION:4.0" : "VERSION:3.0", cancellationToken);

			if (target == VCardVersion.V3_0 && !card.Properties.Any (p => p.Name == "N"))
				WriteLine (stream, "N:;;;;", cancellationToken);

			foreach (var property in card.Properties)
				WriteProperty (stream, property, card.Version, target, depth, cancellationToken);

			WriteLine (stream, "END:VCARD", cancellationToken);
		}

		static void WriteLine (Stream stream, string line, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			var bytes = Utf8.GetBytes (line);
			int start = 0, capacity = 75;

			while (bytes.Length - start > capacity) {
				cancellationToken.ThrowIfCancellationRequested ();
				int end = start + capacity;

				// The limit is 75 octets, including the leading space on continuation lines.
				// If the boundary splits a UTF-8 character, move the whole character to the next line.
				while ((bytes[end] & 0xc0) == 0x80)
					end--;

				stream.Write (bytes, start, end - start);
				stream.Write ("\r\n "u8);
				capacity = 74;
				start = end;
			}

			stream.Write (bytes.AsSpan (start));
			stream.Write ("\r\n"u8);
		}

		static void CheckCharacters (string value, bool allowNewlines)
		{
			foreach (char c in value) {
				if ((c < ' ' && c != '\t' && !(allowNewlines && c is '\r' or '\n')) || c == '\x7f')
					throw new FormatException ("Invalid control character in vCard content.");
			}
		}

		static string EncodeText (string value)
		{
			CheckCharacters (value, true);

			return value.Replace ("\\", "\\\\").Replace (",", "\\,").Replace (";", "\\;")
				.Replace ("\r\n", "\n").Replace ('\r', '\n').Replace ("\n", "\\n");
		}

		static string EncodeParameter (string value, bool v4)
		{
			CheckCharacters (value, v4);

			if (v4)
				value = value.Replace ("^", "^^").Replace ("\"", "^'").Replace ("\r\n", "\n").Replace ('\r', '\n').Replace ("\n", "^n");
			else if (value.Contains ('"'))
				throw new NotSupportedException ("vCard 3.0 parameters cannot contain quotation marks.");

			return value.IndexOfAny ([':', ';', ',']) >= 0 || value.Length == 0 || value.Trim ().Length != value.Length
				? "\"" + value + "\"" : value;
		}

		static NotSupportedException Unsupported (string name)
		{
			return new NotSupportedException ($"No lossless conversion is supported for this {name} property.");
		}

		static void CheckPropertyName (string name, bool v4)
		{
			if (name is "BEGIN" or "VERSION" or "END")
				throw new FormatException ("Card delimiters and version metadata are not properties.");

			if (v4 && name is ("AGENT" or "CLASS" or "LABEL" or "MAILER" or "NAME" or "PROFILE" or "SORT-STRING"))
				throw Unsupported (name);

			if (!v4 && name is ("ANNIVERSARY" or "BIRTHPLACE" or "CLIENTPIDMAP" or "DEATHDATE" or "DEATHPLACE" or
				"GENDER" or "KIND" or "LANG" or "MEMBER" or "RELATED" or "XML"))
				throw Unsupported (name);
		}

		static string? SingleParameter (Dictionary<string, List<string>> parameters, string key)
		{
			if (!parameters.TryGetValue (key, out var values))
				return null;

			if (values.Count != 1)
				throw new FormatException ($"Expected one {key} value.");

			return values[0];
		}

		static void ConvertPreference (Dictionary<string, List<string>> parameters, bool v4, string name)
		{
			var pref = SingleParameter (parameters, "PREF");

			parameters.TryGetValue ("TYPE", out var types);

			bool preferred = types?.Contains ("pref", StringComparer.OrdinalIgnoreCase) == true;

			if (pref != null && (!int.TryParse (pref, NumberStyles.None, CultureInfo.InvariantCulture, out int rank) || rank is < 1 or > 100))
				throw new FormatException ("PREF must be an integer between 1 and 100.");

			// TYPE=PREF is a flag in 3.0; PREF is a rank in 4.0 (1 is highest).
			// Converting a lower rank to the flag would silently promote the property.
			if (v4 && preferred) {
				if (pref != null && pref != "1")
					throw Unsupported (name);

				types!.RemoveAll (s => s.Equals ("pref", StringComparison.OrdinalIgnoreCase));

				if (types.Count == 0)
					parameters.Remove ("TYPE");

				parameters["PREF"] = ["1"];
			} else if (!v4 && pref != null) {
				if (pref != "1" || name is not ("TEL" or "EMAIL" or "ADR" or "LABEL"))
					throw Unsupported (name);

				if (types == null)
					parameters["TYPE"] = types = [];

				if (!preferred)
					types.Add ("PREF");

				parameters.Remove ("PREF");
			}
		}

		static string FormatComponents (VCardProperty property, bool text)
		{
			var name = property.Name;
			var fields = new List<string> ();
			int required = name == "N" ? 5 : name == "ADR" ? 7 : 0;

			if ((!VCardSyntax.IsStructured (name) && property.Components.Count > 1) ||
				(required > 0 && property.Components.Count > required) || (name == "GENDER" && property.Components.Count > 2))
				throw new FormatException ($"Unexpected number of components for {name}.");

			foreach (var component in property.Components) {
				if (component.Count > 1 && !(VCardSyntax.IsList (name) || VCardSyntax.IsComponentList (name)))
					throw new FormatException ($"{name} cannot contain a list in this component.");

				if (!text) {
					foreach (var value in component)
						CheckCharacters (value, false);
				}

				fields.Add (text ? string.Join (",", component.Select (EncodeText)) : string.Join (",", component));
			}

			while (fields.Count < required)
				fields.Add ("");

			return string.Join (";", fields);
		}

		static string FormatDate (string date, bool v4, bool hasTime, string name)
		{
			if (DateOnly.TryParseExact (date, ["yyyyMMdd", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
				return day.ToString (v4 ? "yyyyMMdd" : "yyyy-MM-dd", CultureInfo.InvariantCulture);

			if (v4) {
				// Use a leap year to validate month and day without rejecting a yearless Feb 29.
				if (date.StartsWith ("--", StringComparison.Ordinal) &&
					DateOnly.TryParseExact ("2000" + date[2..], ["yyyyMMdd", "yyyyMM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
					return "--" + day.ToString ("MMdd", CultureInfo.InvariantCulture);

				if (Regex.IsMatch (date, @"\A---(0[1-9]|[12][0-9]|3[01])\z") ||
					(!hasTime && Regex.IsMatch (date, @"\A([0-9]{4}|([0-9]{4}-|--)(0[1-9]|1[0-2]))\z")) ||
					(hasTime && date.Length == 0))
					return date;
			}

			throw Unsupported (name);
		}

		static string FormatDateProperty (string value, string? type, bool v4, string name, Dictionary<string, List<string>> parameters)
		{
			if (v4 && type == "text")
				return EncodeText (value);

			if (type is not (null or "date" or "date-time" or "date-and-or-time"))
				throw Unsupported (name);

			int t = value.IndexOf ('T');
			var result = FormatDate (t == -1 ? value : value[..t], v4, t >= 0, name);

			if (t >= 0) {
				const string hour = "(?:[01][0-9]|2[0-3])", minute = "[0-5][0-9]", second = "(?:[0-5][0-9]|60)";
				string zone = v4 ? $"(?:Z|[+-]{hour}(?:{minute})?)?" : $"(?:Z|[+-]{hour}:?{minute})?";
				string clock = v4 ? $"{hour}(?:{minute}(?:{second})?)?" : $@"{hour}:?{minute}:?{second}(?:\.[0-9]+)?";

				if (v4 && t == 0)
					clock = $"(?:{clock}|-{minute}(?:{second})?|--{second})";

				var time = v4 ? value[(t + 1)..].Replace (":", "") : value[(t + 1)..];

				if (!Regex.IsMatch (time, $@"\A{clock}{zone}\z"))
					throw Unsupported (name);

				result += "T" + time;
			}

			if (type != null)
				parameters["VALUE"] = [v4 ? "date-and-or-time" : t == -1 ? "date" : "date-time"];

			return result;
		}

		static string FormatBinary (string name, byte[] bytes, Dictionary<string, List<string>> parameters, bool v4, VCardVersion source)
		{
			var base64 = Convert.ToBase64String (bytes);
			var mime = SingleParameter (parameters, "MEDIATYPE");
			string top = name is "PHOTO" or "LOGO" ? "image" : name == "SOUND" ? "audio" : "application";

			if (name is not ("PHOTO" or "LOGO" or "KEY" or "SOUND") && !name.StartsWith ("X-", StringComparison.Ordinal))
				throw Unsupported (name);

			if (mime != null && (mime.Split ('/').Length != 2 || mime.Split ('/').Any (s => s.Length == 0 ||
				s.Any (c => !char.IsAsciiLetterOrDigit (c) && c is not ('+' or '-' or '.' or '_')))))
				throw Unsupported (name);

			parameters.Remove ("ENCODING");
			parameters.Remove ("VALUE");

			if (name.StartsWith ("X-", StringComparison.Ordinal))
				parameters["VALUE"] = [v4 ? "uri" : "binary"];

			if (v4) {
				if (source != VCardVersion.V4_0 && parameters.ContainsKey ("TYPE")) {
					var subtype = SingleParameter (parameters, "TYPE")!;

					VCardSyntax.ValidateToken (subtype);

					string inferred = (name, subtype.ToUpperInvariant ()) switch {
						("KEY", "PGP") => "application/pgp-keys",
						("KEY", "X509") => "application/pkix-cert",
						_ => top + "/" + subtype.ToLowerInvariant ()
					};

					if (mime != null && !mime.Equals (inferred, StringComparison.OrdinalIgnoreCase))
						throw Unsupported (name);

					mime = inferred;
					parameters.Remove ("TYPE");
				}

				return "data:" + (mime ?? "application/octet-stream") + ";base64," + base64;
			}

			if (source == VCardVersion.V4_0 && parameters.ContainsKey ("TYPE"))
				throw Unsupported (name);

			if (mime != null) {
				var subtype = (name, mime.ToLowerInvariant ()) switch {
					("KEY", "application/pgp-keys") => "PGP",
					("KEY", "application/pkix-cert") => "X509",
					_ => mime.Split ('/')[1]
				};

				if (!mime.StartsWith (top + "/", StringComparison.OrdinalIgnoreCase) ||
					(parameters.ContainsKey ("TYPE") && !subtype.Equals (SingleParameter (parameters, "TYPE"), StringComparison.OrdinalIgnoreCase)))
					throw Unsupported (name);

				parameters["TYPE"] = [subtype];
				parameters.Remove ("MEDIATYPE");
			}

			parameters["ENCODING"] = ["b"];

			return base64;
		}

		static string FormatValue (VCardProperty property, VCardVersion source, VCardVersion target,
			Dictionary<string, List<string>> parameters, int depth, CancellationToken cancellationToken)
		{
			bool v4 = target == VCardVersion.V4_0;
			string name = property.Name;
			string? type = SingleParameter (parameters, "VALUE")?.ToLowerInvariant ();

			if (property.Binary != null || property.Agent != null) {
				if (property.Components.Count != 0 || (property.Agent != null && property.Binary != null))
					throw new FormatException ($"{name} has conflicting values.");

				if (property.Binary != null) {
					var encoding = SingleParameter (parameters, "ENCODING")?.ToUpperInvariant ();

					if (type is not (null or "binary" or "uri") || encoding is not (null or "B" or "BASE64"))
						throw Unsupported (name);

					return FormatBinary (name, property.Binary, parameters, v4, source);
				}

				if (name != "AGENT" || v4 || type is not (null or "vcard"))
					throw Unsupported (name);

				using var nested = new MemoryStream ();

				WriteCard (nested, property.Agent!, target, depth + 1, cancellationToken);

				return EncodeText (Utf8.GetString (nested.ToArray ()));
			}

			if (parameters.ContainsKey ("ENCODING") || type == "binary")
				throw new FormatException ($"{name} lacks decoded binary data.");

			bool text = VCardSyntax.IsText (property, source);

			if (type == "ptext" && source != VCardVersion.V4_0) {
				parameters["VALUE"] = ["text"];
				type = "text";
				text = true;
			}

			if (!text && (VCardSyntax.IsStructured (name) || VCardSyntax.IsList (name)))
				throw Unsupported (name);

			if (name is "BDAY" or "ANNIVERSARY" or "TEL" or "EMAIL") {
				if (property.Components.Count > 1 || (property.Components.Count == 1 && property.Components[0].Count > 1))
					throw new FormatException ($"{name} requires a single value.");
			}

			if (name is "BDAY" or "ANNIVERSARY")
				return FormatDateProperty (property.Value, type, v4, name, parameters);

			if (name is "TEL" or "EMAIL") {
				string value = property.Value;

				if (type == "uri")
					CheckCharacters (value, false);

				if (type == "uri" && (name == "EMAIL" || !v4)) {
					string scheme = name == "EMAIL" ? "mailto:" : "tel:";

					// Only strip the scheme for a plain address or number. URI parameters,
					// headers, or percent escapes need more than a prefix removal to preserve meaning.
					if (!value.StartsWith (scheme, StringComparison.OrdinalIgnoreCase) || value.Length == scheme.Length ||
						value.IndexOfAny (['?', '#', ';', '%', ',']) >= 0)
						throw Unsupported (name);

					value = value[scheme.Length..];
					type = "text";
				}

				if (type is not (null or "uri" or "text" or "phone-number"))
					throw Unsupported (name);

				if (name == "EMAIL" && type == "phone-number")
					throw Unsupported (name);

				if (type == "uri")
					return value;

				if (!v4 || name == "EMAIL")
					parameters.Remove ("VALUE");
				else if (type != null || source != target)
					parameters["VALUE"] = ["text"];

				return EncodeText (value);
			}

			if (source != target && (source == VCardVersion.V4_0 || v4)) {
				if (!v4 && name is ("PHOTO" or "LOGO" or "SOUND" or "KEY") &&
					property.Value.StartsWith ("data:", StringComparison.OrdinalIgnoreCase)) {
					string uri = FormatComponents (property, false);
					int comma = uri.IndexOf (',');

					if (comma <= 5 || !uri[..comma].EndsWith (";base64", StringComparison.OrdinalIgnoreCase))
						throw Unsupported (name);

					int end = comma - ";base64".Length;

					if (end < 5)
						throw Unsupported (name);

					string mime = uri[5..end];
					var declared = SingleParameter (parameters, "MEDIATYPE");

					if (declared != null && !mime.Equals (declared, StringComparison.OrdinalIgnoreCase))
						throw Unsupported (name);

					if (mime.Length > 0)
						parameters["MEDIATYPE"] = [mime];

					return FormatBinary (name, Base64.DecodeFromChars (uri.AsSpan (comma + 1)), parameters, false, source);
				}

				if (name is "GEO" or "TZ" or "REV")
					throw Unsupported (name);

				if (name is "UID" or "KEY") {
					if (v4 && text) {
						parameters["VALUE"] = ["text"];
					} else if (!v4) {
						if (name == "KEY" && !text)
							throw Unsupported (name);

						parameters.Remove ("VALUE");

						return FormatComponents (property, true);
					}
				}

				if (name is "PHOTO" or "LOGO" or "SOUND") {
					if (parameters.ContainsKey (v4 ? "TYPE" : "MEDIATYPE"))
						throw Unsupported (name);

					parameters["VALUE"] = ["uri"];
				}
			}

			return FormatComponents (property, text);
		}

		static void WriteProperty (Stream stream, VCardProperty property, VCardVersion source, VCardVersion target, int depth, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested ();

			var line = new StringBuilder ();
			string name = property.Name;
			bool v4 = target == VCardVersion.V4_0;
			var parameters = property.Parameters.ToDictionary (p => p.Key, p => new List<string> (p.Value), StringComparer.OrdinalIgnoreCase);

			CheckPropertyName (name, v4);

			if (property.Group != null) {
				VCardSyntax.ValidateToken (property.Group);
				line.Append (property.Group).Append ('.');
			}

			line.Append (name);

			// A 2.1 reader has already decoded the transfer encoding and character set.
			if (source == VCardVersion.V2_1) {
				parameters.Remove ("CHARSET");

				if (SingleParameter (parameters, "ENCODING")?.ToUpperInvariant () is "QUOTED-PRINTABLE" or "8BIT" or "7BIT")
					parameters.Remove ("ENCODING");
			}

			ConvertPreference (parameters, v4, name);

			var value = FormatValue (property, source, target, parameters, depth, cancellationToken);

			foreach (var (key, values) in parameters) {
				cancellationToken.ThrowIfCancellationRequested ();
				VCardSyntax.ValidateToken (key);

				string param = key.ToUpperInvariant ();

				if (param == "CHARSET" || (!v4 && param is ("ALTID" or "PID" or "MEDIATYPE" or "SORT-AS" or "CALSCALE" or "GEO" or "TZ" or "LABEL")))
					throw Unsupported (name);

				if (values.Count == 0)
					throw new FormatException ($"Empty {key} parameter.");

				line.Append (';').Append (param).Append ('=').AppendJoin (",", values.Select (s => EncodeParameter (s, v4)));
			}

			WriteLine (stream, line.Append (':').Append (value).ToString (), cancellationToken);
		}
	}
}
