// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using DoodleMail.Storage;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Selects the text size and row spacing of the message list and folder tree.
	/// </summary>
	internal enum ListDensity { Small, Medium, Large }

	/// <summary>
	/// Determines when selecting a single message marks it as read.
	/// </summary>
	internal enum AutoReadMode { Immediately, AfterDelay, Never }

	/// <summary>
	/// Stores a reader or composer font preference.
	/// </summary>
	/// <remarks>
	/// Size is stored in typographic points rather than WPF device-independent units, so the preference can also be expressed as a CSS point size.
	/// </remarks>
	/// <param name="Family">Typeface family name.</param>
	/// <param name="Points">Font size in typographic points.</param>
	internal sealed record MailFont (string Family, double Points)
	{
		/// <summary>
		/// Font sizes, in typographic points, offered for reading and composing and accepted in saved preferences.
		/// </summary>
		internal static readonly double[] Sizes = [8, 9, 10, 10.5, 11, 12, 14, 16, 18, 20, 24, 28, 32, 36, 48, 72];

		/// <summary>
		/// Formats a font family for insertion in a reader stylesheet.
		/// </summary>
		/// <remarks>
		/// Quotes the family as a CSS string, escapes delimiters and less-than signs, and appends a generic fallback.
		/// </remarks>
		/// <param name="name">Font family name from the typography preferences.</param>
		/// <returns>A font-family value ending with sans-serif.</returns>
		internal static string CssFamily (string name)
		{
			return "'" + name.Replace ("\\", "\\\\").Replace ("'", "\\'").Replace ("<", "\\3c ") + "',sans-serif";
		}

		/// <summary>
		/// Gets whether the font can be used as a saved mail preference.
		/// </summary>
		/// <remarks>
		/// Checks the family text and the supported point sizes, not whether the typeface is installed.
		/// </remarks>
		/// <value>True for a nonblank family of at most 256 characters without controls and a supported size.</value>
		internal bool IsValid {
			get {
				return !string.IsNullOrWhiteSpace (Family) && Family.Length <= 256 && !Family.Any (char.IsControl) && Sizes.Contains (Points);
			}
		}
	}

	/// <summary>
	/// Stores font choices and when to apply them over an HTML message's styling.
	/// </summary>
	/// <remarks>
	/// Plain text uses the reading font. In HTML mail the author’s family and size are preserved unless their respective override is enabled.
	/// </remarks>
	/// <param name="Reading">The font used to display message text.</param>
	/// <param name="Composing">The preferred composer font.</param>
	/// <param name="OverrideHtmlFamily">Whether to replace the author's font family for HTML mail.</param>
	/// <param name="OverrideHtmlSize">Whether to replace the author's font size for HTML mail.</param>
	internal sealed record MailTypography (MailFont Reading, MailFont Composing, bool OverrideHtmlFamily, bool OverrideHtmlSize)
	{
		/// <summary>
		/// Default reading and composing fonts, with both overrides for authored HTML disabled.
		/// </summary>
		internal static readonly MailTypography Default = new MailTypography (new MailFont ("Segoe UI", 12), new MailFont ("Segoe UI", 10.5), false, false);

		/// <summary>
		/// Builds the font declarations to apply to the reader body.
		/// </summary>
		/// <remarks>
		/// Plain text always uses the reading font. For authored HTML the family and size overrides are independent.
		/// </remarks>
		/// <param name="html">Whether the selected MIME body is authored HTML.</param>
		/// <returns>CSS declarations with important priority, or an empty string if neither override applies.</returns>
		internal string ReaderCss (bool html)
		{
			var face = !html || OverrideHtmlFamily ? $"font-family:{MailFont.CssFamily (Reading.Family)}!important;" : "";
			var size = !html || OverrideHtmlSize ? FormattableString.Invariant ($"font-size:{Reading.Points}pt!important;") : "";
			return face + size;
		}
	}

	/// <summary>
	/// Identifies a folder's saved sort preference and default ordering field.
	/// </summary>
	/// <remarks>
	/// Local and remote folders have separate preference keys. A folder's default field remains available when the user has not saved an explicit ordering.
	/// </remarks>
	/// <param name="Key">Settings key scoped to the local or account folder.</param>
	/// <param name="DefaultField">Field to use when no valid override is stored.</param>
	internal sealed record FolderSortPreference (string Key, MailSortField DefaultField)
	{
		/// <summary>
		/// Stores the JSON representation of a folder sort override.
		/// </summary>
		/// <remarks>
		/// Storing the field name and direction separately distinguishes descending order from the choice of which metadata to sort.
		/// </remarks>
		/// <param name="Field">Sort field stored by enum name rather than numeric value.</param>
		/// <param name="Descending">Whether to reverse the field's order.</param>
		sealed record SavedSort (string Field, bool Descending);

		/// <summary>
		/// Identifies sort preferences for a local archive folder.
		/// </summary>
		/// <remarks>
		/// Keys use the numeric ID instead of the display name, so renaming the folder does not change its preference key.
		/// </remarks>
		/// <param name="id">Local folder identifier.</param>
		/// <returns>The folder-specific key and default date sort field.</returns>
		internal static FolderSortPreference Local (long id)
		{
			return new FolderSortPreference (FormattableString.Invariant ($"folderSort/local/{id}"), MailSortField.Date);
		}

		/// <summary>
		/// Identifies sort preferences for an account folder.
		/// </summary>
		/// <remarks>
		/// Account IDs isolate folders with the same name. POP3 defaults to date order; other accounts default to mailbox order.
		/// </remarks>
		/// <param name="account">Account owning the folder.</param>
		/// <param name="folder">Folder name used to scope the setting within the account.</param>
		/// <returns>The folder-specific key and default sort field.</returns>
		internal static FolderSortPreference Account (MailAccount account, string folder)
		{
			return new FolderSortPreference ($"folderSort/account/{account.Id:D}/{folder}", account.Provider == MailHost.Pop3 ? MailSortField.Date : MailSortField.Index);
		}

		/// <summary>
		/// Reads this folder's saved sort override.
		/// </summary>
		/// <remarks>
		/// Unrecognized field names are ignored rather than interpreted as a new ordering. The caller supplies its default when no override is returned.
		/// </remarks>
		/// <param name="preferences">Settings file to inspect.</param>
		/// <returns>The saved field and direction, or null if absent, unreadable, or invalid.</returns>
		internal (MailSortField Field, bool Descending)? Read (Preferences preferences)
		{
			var sort = preferences.Get<SavedSort> (Key);

			if (sort == null)
				return null;

			if (sort.Field != null && Enum.IsDefined (typeof (MailSortField), sort.Field))
				return (Enum.Parse<MailSortField> (sort.Field), sort.Descending);

			Trace.TraceWarning ("Invalid folder sort preference; using the default sort.");

			return null;
		}

		/// <summary>
		/// Stores or clears the sort override for this folder.
		/// </summary>
		/// <remarks>
		/// A null field removes the preference entirely, so a future read can follow the folder default.
		/// </remarks>
		/// <param name="preferences">Settings file to update.</param>
		/// <param name="field">Sort field, or null to clear the override.</param>
		/// <param name="descending">Direction used when saving a field.</param>
		/// <exception cref="IOException">
		/// The settings file is malformed or could not be updated.
		/// </exception>
		internal void Save (Preferences preferences, MailSortField? field, bool descending)
		{
			preferences.Set (Key, field.HasValue ? new SavedSort (field.Value.ToString (), descending) : null);
		}
	}

	/// <summary>
	/// Reads and persists desktop preferences in a JSON settings file.
	/// </summary>
	/// <remarks>
	/// Missing settings can fall back to defaults. Writes preserve unrelated keys and do not replace malformed JSON.
	/// </remarks>
	internal sealed class Preferences
	{
		readonly string path;

		/// <summary>
		/// Gets or saves the automatic read policy independently of the preferred delay.
		/// </summary>
		internal AutoReadMode AutomaticRead {
			get {
				var saved = Get<string> ("autoReadMode");

				if (saved == null)
					return Get<int?> ("autoReadSeconds") == 0 ? AutoReadMode.Never : AutoReadMode.AfterDelay;

				if (Enum.TryParse<AutoReadMode> (saved, out var mode) && Enum.IsDefined (mode))
					return mode;

				Trace.TraceWarning ("Unknown automatic read mode; using the delayed policy.");
				return AutoReadMode.AfterDelay;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("autoReadMode", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves the time a single unread message must stay selected in delayed mode.
		/// </summary>
		/// <value>One through 86400 seconds. The default is five seconds.</value>
		internal int AutoReadSeconds {
			get {
				int seconds = Get<int?> ("autoReadSeconds") ?? 5;

				if (seconds == 0)
					return 5;

				if (seconds is >= 1 and <= 86400)
					return seconds;

				Trace.TraceWarning ("Invalid automatic read delay; using five seconds.");
				return 5;
			}
			set {
				ArgumentOutOfRangeException.ThrowIfNegativeOrZero (value);
				ArgumentOutOfRangeException.ThrowIfGreaterThan (value, 86400);
				Set ("autoReadSeconds", value);
			}
		}

		/// <summary>
		/// Gets or saves the list density, using Medium when no recognized preset is stored.
		/// </summary>
		internal ListDensity Density {
			get {
				switch (Get<string> ("listDensity")) {
				case "Small": return ListDensity.Small;
				case "Large": return ListDensity.Large;
				case "Medium":
				case null: return ListDensity.Medium;
				default:
					Trace.TraceWarning ("Unknown list density; using Medium.");
					return ListDensity.Medium;
				}
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("listDensity", value.ToString ());
			}
		}

		/// <summary>
		/// Selects the settings file without opening it.
		/// </summary>
		/// <remarks>
		/// Reads load the current contents on demand, and writes create the containing directory when needed.
		/// </remarks>
		/// <param name="path">Path to the JSON file, including its directory.</param>
		public Preferences (string path)
		{
			this.path = path;
		}

		/// <summary>
		/// Preferences backed by the current user's DoodleMail settings file in local application data.
		/// </summary>
		internal static readonly Preferences User = new Preferences (Path.Combine (
			Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "settings.json"));
		static readonly JsonSerializerOptions options = new JsonSerializerOptions () {
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, RespectRequiredConstructorParameters = true
		};

		/// <summary>
		/// Gets or saves the fonts and override settings for displaying and composing mail.
		/// </summary>
		/// <remarks>
		/// Reading falls back to the full default typography if either saved font is missing or invalid.
		/// </remarks>
		/// <value>Reading and composing fonts and the independent HTML family and size overrides.</value>
		/// <exception cref="IOException">
		/// The settings file could not be updated.
		/// </exception>
		internal MailTypography Typography {
			get {
				var saved = Get<MailTypography> ("mailTypography");

				if (saved == null)
					return MailTypography.Default;

				if (saved.Reading?.IsValid == true && saved.Composing?.IsValid == true)
					return saved;

				Trace.TraceWarning ("Invalid mail font preference; using the default fonts.");

				return MailTypography.Default;
			}
			set {
				Set ("mailTypography", value);
			}
		}

		/// <summary>
		/// Gets or saves the preferred body format for new messages.
		/// </summary>
		/// <remarks>
		/// Only HTML and plain text have persisted representations. Missing or unknown saved values read back as HTML.
		/// </remarks>
		/// <value>The preferred MimeKit text format.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// An unsupported text format was supplied to the setter.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file could not be updated.
		/// </exception>
		internal TextFormat DefaultComposeFormat {
			get {
				switch (Get<string> ("defaultComposeFormat")) {
				case null:
				case "html": return TextFormat.Html;
				case "plain": return TextFormat.Plain;
				default:
					Trace.TraceWarning ("Unsupported new message format; using HTML.");
					return TextFormat.Html;
				}
			}
			set {
				switch (value) {
				case TextFormat.Html: Set ("defaultComposeFormat", "html"); break;
				case TextFormat.Plain: Set ("defaultComposeFormat", "plain"); break;
				default: throw new ArgumentOutOfRangeException (nameof (value));
				}
			}
		}

		JsonObject Load ()
		{
			try {
				using var file = File.OpenRead (path);

				return JsonNode.Parse (file, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
					?? throw new JsonException ("Expected a settings object.");
			} catch (FileNotFoundException) {
				return new JsonObject ();
			} catch (DirectoryNotFoundException) {
				return new JsonObject ();
			}
		}

		/// <summary>
		/// Reads one typed value from the JSON settings object.
		/// </summary>
		/// <remarks>
		/// A missing key, incompatible JSON, or an inaccessible file yields the type's default value; the caller chooses any application-specific fallback.
		/// </remarks>
		/// <typeparam name="T">Type expected for the stored JSON value.</typeparam>
		/// <param name="key">Top-level settings property name.</param>
		/// <returns>The deserialized value, or the default of the requested type.</returns>
		internal T? Get<T> (string key)
		{
			try {
				return Load ()[key] is { } value ? value.Deserialize<T> (options) : default;
			} catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Cannot read DoodleMail setting {0}: {1}", key, ex.Message);
				return default;
			}
		}

		/// <summary>
		/// Updates or removes one top-level JSON setting.
		/// </summary>
		/// <remarks>
		/// Preserves unrelated properties and writes a sibling file before replacing the destination. Malformed existing JSON is left untouched.
		/// </remarks>
		/// <typeparam name="T">Type of value to serialize.</typeparam>
		/// <param name="key">Top-level settings property name.</param>
		/// <param name="value">Value to persist, or null to remove the property.</param>
		/// <exception cref="IOException">
		/// Existing settings are malformed or a file operation failed.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal void Set<T> (string key, T value)
		{
			JsonObject settings;

			try {
				settings = Load ();
			} catch (JsonException ex) {
				throw new IOException ("Cannot update malformed settings.json; the file has been preserved.", ex);
			}

			if (value is null)
				settings.Remove (key);
			else
				settings[key] = JsonSerializer.SerializeToNode (value, options);

			var directory = Path.GetDirectoryName (path)!;

			Directory.CreateDirectory (directory);

			var temporary = Path.Combine (directory, Path.GetRandomFileName ());
			var file = new FileStream (temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);

			try {
				using (file)
					JsonSerializer.Serialize (file, settings, options);

				File.Move (temporary, path, true);
			} finally {
				File.Delete (temporary);
			}
		}
	}
}
