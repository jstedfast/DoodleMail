// SPDX-License-Identifier: GPL-3.0-only

using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace VCardKit {
	/// <summary>
	/// Reads Versit 2.1, vCard 3.0 and vCard 4.0 contact cards.
	/// </summary>
	public static class VCardReader
	{
		static readonly Encoding Utf8 = new UTF8Encoding (false, true);
		const int MaxInput = 16 * 1024 * 1024;
		const int MaxHeader = 32 * 1024;
		const int MaxDepth = 12;
		const int MaxItems = 200000;

		/// <summary>
		/// Reads all complete cards from the current stream position.
		/// </summary>
		/// <remarks>
		/// The caller retains ownership of the stream. A malformed card invalidates the entire
		/// batch. Input is limited to 16 MiB, with additional bounds on nesting and item count.
		/// </remarks>
		/// <param name="source">The readable stream containing the vCard bytes.</param>
		/// <param name="cancellationToken">Cancels reading and parsing without returning a partial batch.</param>
		/// <returns>The cards in input order.</returns>
		/// <exception cref="FormatException">
		/// The batch is empty, malformed, unsupported, or exceeds a reader limit.
		/// </exception>
		public static IReadOnlyList<VCard> Read (Stream source, CancellationToken cancellationToken = default)
		{
			ArgumentNullException.ThrowIfNull (source);

			using var input = new MemoryStream ();
			var buffer = new byte[8192];
			int count;

			while (true) {
				cancellationToken.ThrowIfCancellationRequested ();

				if ((count = source.Read (buffer, 0, buffer.Length)) == 0)
					break;

				if (input.Length + count > MaxInput)
					throw new FormatException ("The vCard batch is too large.");

				input.Write (buffer, 0, count);
			}

			// Latin-1 maps each octet to exactly one character. No UTF-8 or legacy text
			// decoding takes place until folds and transfer encodings have been removed.
			var bytes = input.GetBuffer ().AsSpan (0, (int) input.Length);

			if (bytes.StartsWith ("\uFEFF"u8))
				bytes = bytes[3..];

			cancellationToken.ThrowIfCancellationRequested ();

			var reader = new Parser (Encoding.Latin1.GetString (bytes), new Budget (), cancellationToken);

			return reader.ReadBatch ();
		}

		sealed class Budget
		{
			int embeddedBytes;
			int items;

			/// <summary>
			/// Accounts for model allocations across the entire batch, including nested cards.
			/// </summary>
			public void Add ()
			{
				if (++items > MaxItems)
					throw new FormatException ("The vCard batch contains too many items.");
			}

			/// <summary>
			/// Bounds the total size of strings reparsed as embedded AGENT streams.
			/// </summary>
			public void AddEmbedded (int length)
			{
				embeddedBytes += length;

				if (embeddedBytes > MaxInput)
					throw new FormatException ("The embedded vCards are too large.");
			}
		}

		sealed class Parser
		{
			readonly CancellationToken cancellationToken;
			readonly StringReader lines;
			readonly Budget budget;
			string? next;

			/// <summary>
			/// Starts reading physical lines represented as Latin-1 byte strings.
			/// </summary>
			public Parser (string input, Budget budget, CancellationToken cancellationToken)
			{
				lines = new StringReader (input);
				this.budget = budget;
				this.cancellationToken = cancellationToken;
				next = lines.ReadLine ();
			}

			string Take ()
			{
				cancellationToken.ThrowIfCancellationRequested ();

				var current = next ?? throw new FormatException ("Unexpected end of vCard input.");
				next = lines.ReadLine ();
				return current;
			}

			void SkipBlankLines ()
			{
				while (next is { Length: 0 })
					Take ();
			}

			/// <summary>
			/// Parses all top-level frames without exposing a partial result.
			/// </summary>
			public List<VCard> ReadBatch ()
			{
				var cards = new List<VCard> ();

				SkipBlankLines ();

				while (next != null) {
					ReadBegin ();
					cards.Add (ReadCard (0));
					SkipBlankLines ();
				}

				if (cards.Count == 0)
					throw new FormatException ("No vCards were found.");

				cancellationToken.ThrowIfCancellationRequested ();

				return cards;
			}

			void ReadBegin ()
			{
				var property = ReadHeader (out var first, out _);

				if (property.Name != "BEGIN" || property.Group != null || property.Parameters.Count != 0 ||
					!EqualsToken (ReadValue (first, null), "VCARD"))
					throw new FormatException ("Expected BEGIN:VCARD.");
			}

			VCard ReadCard (int depth)
			{
				if (depth > MaxDepth)
					throw new FormatException ("Too many nested vCards.");

				// Older cards can put VERSION after other properties. Keep their wire values
				// until the version tells us which parameter and escaping rules to apply.
				var properties = new List<(VCardProperty Property, string Raw, bool Bare)> ();
				VCardVersion? version = null;

				budget.Add ();

				while (true) {
					SkipBlankLines ();

					var property = ReadHeader (out var first, out bool bare);
					var raw = ReadValue (first, GetSingle (property, "ENCODING"));

					switch (property.Name) {
					case "BEGIN":
						throw new FormatException ("Unexpected nested BEGIN.");
					case "END":
						if (property.Group != null || property.Parameters.Count != 0 || !EqualsToken (raw, "VCARD"))
							throw new FormatException ("Invalid vCard terminator.");
						break;
					case "VERSION":
						if (version != null || property.Group != null || property.Parameters.Count != 0)
							throw new FormatException ("Invalid vCard version declaration.");

						version = raw switch {
							"2.1" => VCardVersion.V2_1,
							"3.0" => VCardVersion.V3_0,
							"4.0" when properties.Count == 0 => VCardVersion.V4_0,
							_ => throw new FormatException ("Unsupported or misplaced vCard version.")
						};
						continue;
					default:
						if (property.Name == "AGENT" && GetSingle (property, "VALUE")?.ToUpperInvariant () is null or "VCARD" or "INLINE" &&
							(EqualsToken (raw, "BEGIN:VCARD") || (raw.Length == 0 && EqualsToken (next, "BEGIN:VCARD")))) {
							if (raw.Length == 0)
								ReadBegin ();

							property.Agent = ReadCard (depth + 1);
						}

						properties.Add ((property, raw, bare));
						continue;
					}

					break;
				}

				// The RFC 2426 AGENT example omits VERSION and uses a Versit-style
				// unnamed EMAIL parameter. Accept that form only in an embedded card.
				var card = new VCard (version ?? (depth > 0 ? VCardVersion.V3_0 : throw new FormatException ("Missing vCard version.")));

				foreach (var (property, raw, bare) in properties) {
					cancellationToken.ThrowIfCancellationRequested ();

					if (bare && version.HasValue && version != VCardVersion.V2_1)
						throw new FormatException ("Unnamed parameter outside a Versit 2.1 card.");

					DecodeProperty (property, raw, card.Version, depth);
					card.Properties.Add (property);
				}

				return card;
			}

			VCardProperty ReadHeader (out string first, out bool bare)
			{
				var header = new StringBuilder ();
				var piece = Take ();

				// A quoted parameter can span a fold and contain a literal colon.
				// Keep quote state across physical lines so it isn't mistaken for the value separator.
				bool quoted = false;

				while (true) {
					int i = 0;

					while (i < piece.Length) {
						if (piece[i] == ':' && !quoted)
							break;

						if (piece[i++] == '"')
							quoted = !quoted;
					}

					if (header.Length + i > MaxHeader)
						throw new FormatException ("The vCard property header is too large.");

					header.Append (piece, 0, i);

					if (i < piece.Length) {
						first = piece[(i + 1)..];
						break;
					}

					if (!IsFold (next))
						throw new FormatException ("Missing vCard value separator.");

					piece = Take ()[1..];
				}

				var text = DecodeText (Utf8, Encoding.Latin1.GetBytes (header.ToString ()));
				int index = 0;
				var name = ReadUntil (text, ref index, ';');
				int dot = name.IndexOf ('.');
				string? group = null;

				if (dot >= 0) {
					group = name[..dot];
					VCardSyntax.ValidateToken (group);
					name = name[(dot + 1)..];
				}

				budget.Add ();

				var property = new VCardProperty (name) { Group = group };

				bare = false;

				while (index < text.Length) {
					index++;

					var parameter = ReadUntil (text, ref index, ';');
					int equals = parameter.IndexOf ('=');
					string key, values;

					if (equals < 0) {
						// In 2.1, TEL;HOME means TYPE=HOME, but PHOTO;BASE64 names an encoding.
						bare = true;
						values = parameter;
						VCardSyntax.ValidateToken (values);
						key = values.ToUpperInvariant () switch {
							"QUOTED-PRINTABLE" or "BASE64" or "8BIT" or "7BIT" => "ENCODING",
							_ => "TYPE"
						};
					} else {
						key = parameter[..equals].ToUpperInvariant ();
						VCardSyntax.ValidateToken (key);
						values = parameter[(equals + 1)..];
					}

					if (!property.Parameters.TryGetValue (key, out var list)) {
						list = new List<string> ();
						property.Parameters.Add (key, list);
					}

					int start = 0;

					do {
						string value = ReadUntil (values, ref start, ',');

						if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
							value = value[1..^1];

						foreach (char c in value) {
							if (c == '"' || c == '\x7f' || (c < ' ' && c != '\t'))
								throw new FormatException ("Invalid character in vCard parameter.");
						}

						budget.Add ();
						list.Add (value);
					} while (start++ < values.Length);
				}

				return property;
			}

			static string ReadUntil (string text, ref int index, char separator)
			{
				bool quoted = false;
				int start = index;

				while (index < text.Length) {
					if (text[index] == separator && !quoted)
						break;

					if (text[index] == '"')
						quoted = !quoted;

					index++;
				}

				return text[start..index];
			}

			string ReadValue (string first, string? transfer)
			{
				bool base64 = EqualsToken (transfer, "BASE64") || EqualsToken (transfer, "B");
				bool qp = EqualsToken (transfer, "QUOTED-PRINTABLE");
				var value = new StringBuilder (first);

				// Legacy transfer encodings can continue without fold whitespace: a trailing
				// '=' joins quoted-printable lines, and base64 can occupy bare payload lines.
				while (true) {
					bool fold = IsFold (next);

					if (qp && value.Length != 0 && value[^1] == '=') {
						if (next == null)
							throw new FormatException ("Incomplete quoted-printable soft break.");

						value.Length--;
					} else if (!fold && !(base64 && next is { Length: > 0 } && IsBase64Line (next))) {
						return value.ToString ();
					}

					string line = Take ();
					int start = fold ? 1 : 0;

					value.Append (line, start, line.Length - start);
				}
			}

			static bool IsBase64Line (string text)
			{
				foreach (char c in text) {
					if (!char.IsAsciiLetterOrDigit (c) && c is not ('+' or '/' or '=' or ' ' or '\t'))
						return false;
				}

				return true;
			}

			static bool IsFold (string? line)
			{
				return line is { Length: > 0 } && line[0] is ' ' or '\t';
			}

			void DecodeProperty (VCardProperty property, string raw, VCardVersion version, int depth)
			{
				if (version == VCardVersion.V4_0) {
					foreach (var values in property.Parameters.Values) {
						for (int i = 0; i < values.Count; i++)
							values[i] = DecodeCaret (values[i]);
					}

					var preference = GetSingle (property, "PREF");

					if (preference != null && (!int.TryParse (preference, NumberStyles.None, CultureInfo.InvariantCulture, out int rank) || rank is < 1 or > 100))
						throw new FormatException ("PREF must be an integer between 1 and 100.");
				}

				var transfer = GetSingle (property, "ENCODING")?.ToUpperInvariant ();
				var charset = GetSingle (property, "CHARSET");
				var type = GetSingle (property, "VALUE")?.ToUpperInvariant ();

				if (version == VCardVersion.V4_0 && transfer != null ||
					version != VCardVersion.V2_1 && charset != null && !EqualsToken (charset, "UTF-8"))
					throw new FormatException ("Invalid transfer encoding or charset for this vCard version.");

				if (property.Agent != null) {
					if (version == VCardVersion.V4_0 || transfer != null || type is not (null or "VCARD" or "INLINE"))
						throw new FormatException ("Invalid embedded AGENT.");

					return;
				}

				if (type == "BINARY" && transfer is not ("B" or "BASE64"))
					throw new FormatException ("A binary vCard property requires base64 encoding.");

				bool isText = VCardSyntax.IsText (property, version);

				if (version == VCardVersion.V2_1 && transfer == "QUOTED-PRINTABLE" &&
					isText && VCardSyntax.IsStructured (property.Name)) {

					// Legacy exporters encode a literal semicolon as =3B inside a
					// component, but emit structural semicolons unencoded.
					ReadComponents (property, raw, version, GetCharset (charset));
					return;
				}

				var bytes = transfer switch {
					null or "8BIT" => Encoding.Latin1.GetBytes (raw),
					"7BIT" when IsAscii (raw) => Encoding.Latin1.GetBytes (raw),
					"QUOTED-PRINTABLE" when version == VCardVersion.V2_1 => DecodeQuotedPrintable (raw, cancellationToken),
					"B" or "BASE64" => Base64.DecodeFromChars (raw),
					_ => throw new FormatException ("Invalid vCard transfer encoding.")
				};

				// Base64 describes how bytes were transported, not what they represent.
				// Text properties still need charset decoding after the base64 is removed.
				if (type == "BINARY" || (transfer is "B" or "BASE64" && type is null or "INLINE" &&
					(property.Name is "PHOTO" or "LOGO" or "SOUND" or "KEY" || !isText))) {
					property.Binary = bytes;
					return;
				}

				string text = DecodeText (GetCharset (charset), bytes);

				if (property.Name == "AGENT" && version != VCardVersion.V4_0 && type is null or "VCARD" or "INLINE" &&
					text.StartsWith ("BEGIN", StringComparison.OrdinalIgnoreCase)) {

					// Unlike an inline BEGIN/END block, this whole card was escaped as one
					// property value. Remove just that layer before parsing the inner properties.
					var embedded = UnescapeAgent (text);

					budget.AddEmbedded (Utf8.GetByteCount (embedded));

					var nested = new Parser (Encoding.Latin1.GetString (Utf8.GetBytes (embedded)), budget, cancellationToken);

					nested.ReadBegin ();
					property.Agent = nested.ReadCard (depth + 1);
					nested.SkipBlankLines ();

					if (nested.next != null)
						throw new FormatException ("Unexpected data after embedded AGENT.");

					return;
				}

				if (isText)
					ReadComponents (property, text, version, null);
				else
					property.Components.Add (new List<string> { text });
			}

			void ReadComponents (VCardProperty property, string text, VCardVersion version, Encoding? quotedPrintableCharset)
			{
				bool structured = VCardSyntax.IsStructured (property.Name);
				bool list = VCardSyntax.IsList (property.Name) || (version != VCardVersion.V2_1 && VCardSyntax.IsComponentList (property.Name));
				var field = new List<string> ();
				var value = new StringBuilder ();

				for (int i = 0; i <= text.Length; i++) {
					// Poll at each 4096-character boundary rather than on every character.
					// Also check the next index: AppendEscape can skip over the boundary.
					if ((i & 4095) <= 1)
						cancellationToken.ThrowIfCancellationRequested ();

					if (i == text.Length || (structured && text[i] == ';') || (list && text[i] == ',')) {
						budget.Add ();

						string item = value.ToString ();

						if (quotedPrintableCharset != null)
							item = DecodeText (quotedPrintableCharset, DecodeQuotedPrintable (item, cancellationToken));

						field.Add (item);
						value.Clear ();

						if (i == text.Length || text[i] == ';') {
							property.Components.Add (field);

							if (i != text.Length)
								field = new List<string> ();
						}
					} else if (text[i] == '\\') {
						AppendEscape (value, text, ref i);
					} else {
						value.Append (text[i]);
					}
				}
			}

			string UnescapeAgent (string text)
			{
				var value = new StringBuilder ();

				for (int i = 0; i < text.Length; i++) {
					// Poll at each 4096-character boundary or one index later
					// if AppendEscape consumed the character at the boundary.
					if ((i & 4095) <= 1)
						cancellationToken.ThrowIfCancellationRequested ();

					if (text[i] == '\\')
						AppendEscape (value, text, ref i);
					else
						value.Append (text[i]);
				}

				return value.ToString ();
			}

			static void AppendEscape (StringBuilder value, string text, ref int index)
			{
				if (++index == text.Length)
					throw new FormatException ("Incomplete vCard escape.");

				switch (text[index]) {
				case 'n': case 'N': value.Append ('\n'); break;
				case '\\': case ',': case ';': case ':': value.Append (text[index]); break;
				default: value.Append ('\\').Append (text[index]); break;
				}
			}
		}

		static bool IsAscii (string text)
		{
			foreach (char c in text) {
				if (c > 127)
					return false;
			}

			return true;
		}

		static bool EqualsToken (string? left, string right)
		{
			return string.Equals (left, right, StringComparison.OrdinalIgnoreCase);
		}

		static string? GetSingle (VCardProperty property, string key)
		{
			if (!property.Parameters.TryGetValue (key, out var values))
				return null;

			if (values.Count != 1 || values[0].Length == 0)
				throw new FormatException ("Expected one nonempty vCard parameter value.");

			return values[0];
		}

		static string DecodeCaret (string text)
		{
			if (!text.Contains ('^'))
				return text;

			var result = new StringBuilder ();

			for (int i = 0; i < text.Length; i++) {
				if (text[i] == '^' && i + 1 < text.Length) {
					switch (text[i + 1]) {
					case '^': result.Append ('^'); i++; continue;
					case '\'': result.Append ('"'); i++; continue;
					case 'n': result.Append ('\n'); i++; continue;
					}
				}

				result.Append (text[i]);
			}

			return result.ToString ();
		}

		static Encoding GetCharset (string? charset)
		{
			if (charset == null || EqualsToken (charset, "UTF-8"))
				return Utf8;

			try {
				var encoding = CodePagesEncodingProvider.Instance.GetEncoding (charset, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
					?? Encoding.GetEncoding (charset, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

				return encoding;
			} catch (ArgumentException ex) {
				throw new FormatException ("Unknown vCard charset.", ex);
			} catch (NotSupportedException ex) {
				throw new FormatException ("Unsupported vCard charset.", ex);
			}
		}

		static string DecodeText (Encoding encoding, byte[] bytes)
		{
			try {
				string value = encoding.GetString (bytes);

				if (value.Contains ('\0'))
					throw new FormatException ("Unexpected NUL in vCard text.");

				return value;
			} catch (DecoderFallbackException ex) {
				throw new FormatException ("Invalid bytes for the vCard charset.", ex);
			}
		}

		static byte[] DecodeQuotedPrintable (string raw, CancellationToken cancellationToken)
		{
			using var result = new MemoryStream (raw.Length);

			for (int i = 0; i < raw.Length; i++) {
				// Poll at each 4096-character boundary or up to two indices later:
				// a quoted-printable =XX escape consumes three characters at once.
				if ((i & 4095) <= 2)
					cancellationToken.ThrowIfCancellationRequested ();

				int value = raw[i];

				if (value == '=') {
					if (i + 2 >= raw.Length || !Uri.IsHexDigit (raw[i + 1]) || !Uri.IsHexDigit (raw[i + 2]))
						throw new FormatException ("Invalid vCard quoted-printable escape.");

					value = (Uri.FromHex (raw[i + 1]) << 4) | Uri.FromHex (raw[i + 2]);
					i += 2;
				}

				result.WriteByte ((byte) value);
			}

			return result.ToArray ();
		}
	}
}
