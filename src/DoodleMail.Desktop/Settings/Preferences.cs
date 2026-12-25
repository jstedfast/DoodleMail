// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using DoodleMail.Storage;
using MimeKit.Text;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Selects the text size and row spacing of the message list and folder tree.
	/// </summary>
	/// <remarks>
	/// This preset changes the surrounding mail interface, not the fonts used to read or compose a message.
	/// </remarks>
	internal enum ListDensity
	{
		/// <summary>
		/// Fits more entries on screen with smaller text and tighter spacing.
		/// </summary>
		Small,

		/// <summary>
		/// Uses the default text size and row spacing.
		/// </summary>
		Medium,

		/// <summary>
		/// Increases the text size and space between entries.
		/// </summary>
		Large
	}

	/// <summary>
	/// Selects what appears beside each sender in the message list.
	/// </summary>
	/// <remarks>
	/// Choosing a visual does not grant permission to fetch a sender's photo from an online service.
	/// </remarks>
	internal enum SenderDisplay
	{
		/// <summary>
		/// Shows a participant photo, a permitted sender logo or colored initials.
		/// </summary>
		SenderImages,

		/// <summary>
		/// Offers a selection checkbox in place of the avatar.
		/// </summary>
		Checkboxes,

		/// <summary>
		/// Shows the participant label without a leading avatar or checkbox.
		/// </summary>
		NameOnly
	}

	/// <summary>
	/// Selects an ungrouped list, flat conversations, or indented reply threads.
	/// </summary>
	/// <remarks>
	/// The grouped modes use the same conversation membership but present reply ancestry differently.
	/// The reading pane has its own conversation preference.
	/// </remarks>
	internal enum MessageGrouping
	{
		/// <summary>
		/// Lists each message independently in folder sort order.
		/// </summary>
		None,

		/// <summary>
		/// Lists replies by receipt time at one level beneath each conversation root.
		/// </summary>
		Conversation,

		/// <summary>
		/// Indents replies beneath their parents and allows individual branches to be collapsed.
		/// </summary>
		Thread
	}

	/// <summary>
	/// Controls where the message list shows an available preview and how many lines it uses.
	/// </summary>
	/// <remarks>
	/// The layout controls how much of the message snippet fits in a row, not how much of the body is cached.
	/// </remarks>
	internal enum PreviewLayout
	{
		/// <summary>
		/// Uses one line on cards and an inline preview in the table layout.
		/// </summary>
		PaneBased,

		/// <summary>
		/// Omits the preview from the row.
		/// </summary>
		Off,

		/// <summary>
		/// Places the preview on the subject line.
		/// </summary>
		Inline,

		/// <summary>
		/// Reserves up to one separate line for the preview.
		/// </summary>
		OneLine,

		/// <summary>
		/// Allows the preview to wrap onto a second line.
		/// </summary>
		TwoLines
	}

	/// <summary>
	/// Selects how ordinary paste treats formatted clipboard text in an HTML message.
	/// </summary>
	/// <remarks>
	/// An explicit choice on the Paste menu overrides the default for that insertion only.
	/// </remarks>
	internal enum HtmlPasteMode
	{
		/// <summary>
		/// Inserts plain text without the clipboard's markup.
		/// </summary>
		TextOnly,

		/// <summary>
		/// Adapts pasted rich text to the formatting at the insertion point.
		/// </summary>
		MergeFormatting,

		/// <summary>
		/// Preserves supported formatting from the clipboard's HTML fragment.
		/// </summary>
		KeepSourceFormatting
	}

	/// <summary>
	/// Selects which neighboring message to open after moving the displayed message.
	/// </summary>
	/// <remarks>
	/// Directions refer to the visible list order, not necessarily chronological order.
	/// </remarks>
	internal enum AfterMove
	{
		/// <summary>
		/// Leaves the reading pane empty.
		/// </summary>
		None,

		/// <summary>
		/// Selects the row following the moved message when available.
		/// </summary>
		Next,

		/// <summary>
		/// Selects the row preceding the moved message when available.
		/// </summary>
		Previous
	}

	/// <summary>
	/// Selects the desktop interface palette without changing message formatting.
	/// </summary>
	/// <remarks>
	/// The system option tracks the desktop preference rather than storing its current light or dark value.
	/// </remarks>
	internal enum AppearanceMode
	{
		/// <summary>
		/// Follows the operating system's appearance.
		/// </summary>
		System,

		/// <summary>
		/// Requests light surfaces and dark text.
		/// </summary>
		Light,

		/// <summary>
		/// Requests dark surfaces and light text.
		/// </summary>
		Dark
	}

	/// <summary>
	/// Selects the accent for interface actions and navigation independently of the appearance mode.
	/// </summary>
	/// <remarks>
	/// These are the original picker colors. <see cref="ThemePalette"/> adjusts the brushes for
	/// specific controls and substitutes system colors in high contrast.
	/// </remarks>
	internal enum AccentColorChoice
	{
		/// <summary>
		/// The default blue accent.
		/// </summary>
		Blue,

		/// <summary>
		/// The orange accent with separate dark-theme shades.
		/// </summary>
		Orange,

		/// <summary>
		/// The red accent.
		/// </summary>
		Red,

		/// <summary>
		/// The green accent.
		/// </summary>
		Green,

		/// <summary>
		/// The purple accent.
		/// </summary>
		Purple,

		/// <summary>
		/// The pink accent.
		/// </summary>
		Pink
	}

	/// <summary>
	/// Determines when selecting a single message marks it as read.
	/// </summary>
	/// <remarks>
	/// The Unread filter can suppress automatic changes independently of this policy.
	/// </remarks>
	internal enum AutoReadMode
	{
		/// <summary>
		/// Marks the displayed selection as read without starting a timer.
		/// </summary>
		Immediately,

		/// <summary>
		/// Requires the selection to remain displayed for <see cref="Preferences.AutoReadSeconds"/>.
		/// </summary>
		AfterDelay,

		/// <summary>
		/// Leaves read state unchanged until an explicit action.
		/// </summary>
		Never,

		/// <summary>
		/// Marks the displayed message as read when the user leaves it.
		/// </summary>
		OnSelectionChange
	}

	/// <summary>
	/// Selects whether responding to incoming read-receipt requests requires confirmation.
	/// </summary>
	/// <remarks>
	/// This policy applies only to eligible incoming requests. It does not add a receipt request to outgoing mail.
	/// </remarks>
	internal enum ReadReceiptPolicy
	{
		/// <summary>
		/// Asks before sending a receipt.
		/// </summary>
		Ask,

		/// <summary>
		/// Sends without asking only if the requested destination matches the return path.
		/// </summary>
		Always,

		/// <summary>
		/// Ignores receipt requests without prompting.
		/// </summary>
		Never
	}

	/// <summary>
	/// Stores a reader or composer font preference.
	/// </summary>
	/// <remarks>
	/// Size is stored in typographic points rather than device-independent pixels so it can also be used as a CSS point size.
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
		/// Selects default reading and composing fonts without overriding authored HTML.
		/// </summary>
		/// <remarks>
		/// The reading font is always 12-point Consolas. Only the composing family depends on the installed fonts.
		/// </remarks>
		/// <param name="families">Installed font family names.</param>
		/// <returns>Typography with an 11-point composer font, preferring Aptos, then Calibri, then Segoe UI.</returns>
		internal static MailTypography CreateDefault (IReadOnlyCollection<string> families)
		{
			var family = families.Contains ("Aptos") ? "Aptos" : families.Contains ("Calibri") ? "Calibri" : "Segoe UI";

			return new MailTypography (new MailFont ("Consolas", 12), new MailFont (family, 11), false, false);
		}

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
		internal sealed record SavedSort (string Field, bool Descending);

		/// <summary>
		/// Gets the cross-account sort preference. Independent mailbox indexes cannot be compared.
		/// </summary>
		internal static FolderSortPreference UnifiedInbox { get; } = new FolderSortPreference ("folderSort/unifiedInbox", MailSortField.Date);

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
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal void Save (Preferences preferences, MailSortField? field, bool descending)
		{
			preferences.Set (Key, field.HasValue ? new SavedSort (field.Value.ToString (), descending) : null);
		}
	}

	/// <summary>
	/// Stores a window's restored size in device-independent pixels.
	/// </summary>
	/// <remarks>
	/// The saved dimensions exclude the maximized state. <see cref="WindowSizePreference"/> checks
	/// them against the current monitor's work area on opening.
	/// </remarks>
	/// <param name="Width">Restored width.</param>
	/// <param name="Height">Restored height.</param>
	internal sealed record WindowDimensions (double Width, double Height)
	{
		/// <summary>
		/// Calculates the largest client size that fits the monitor after allowing for window decorations.
		/// </summary>
		/// <param name="width">Work area width in physical pixels, excluding the taskbar.</param>
		/// <param name="height">Work area height in physical pixels, excluding the taskbar.</param>
		/// <param name="scale">Physical pixels per device-independent pixel on this monitor.</param>
		/// <param name="borders">Combined left and right borders in device-independent pixels.</param>
		/// <param name="chrome">Combined title bar and vertical borders in device-independent pixels.</param>
		/// <returns>Whole device-independent pixels, rounded down to avoid overflowing the work area.</returns>
		internal static WindowDimensions ClientLimit (int width, int height, double scale, double borders, double chrome)
		{
			return new WindowDimensions (Math.Max (1, Math.Floor (width / scale - borders)), Math.Max (1, Math.Floor (height / scale - chrome)));
		}
	}

	/// <summary>
	/// Persists message list column proportions so the table can scale to a different viewport width.
	/// </summary>
	/// <remarks>
	/// Only the sender and receipt-time proportions are stored; the subject uses the remaining width after the view is resized.
	/// </remarks>
	/// <param name="From">Fraction of viewport width assigned to the sender.</param>
	/// <param name="Received">Fraction assigned to receipt time; the subject takes the remainder.</param>
	internal sealed record MessageColumnWidths (double From, double Received);

	/// <summary>
	/// Selects the field the People workspace sorts contacts by.
	/// </summary>
	/// <remarks>
	/// The sort field is independent of the order in which names are displayed in the contact list.
	/// </remarks>
	internal enum ContactSortField
	{
		/// <summary>
		/// Orders contacts by given name.
		/// </summary>
		FirstName,

		/// <summary>
		/// Orders contacts by family name.
		/// </summary>
		LastName,

		/// <summary>
		/// Orders contacts by organization.
		/// </summary>
		Company,

		/// <summary>
		/// Orders contacts by when they were added rather than by a text field.
		/// </summary>
		RecentlyAdded
	}

	/// <summary>
	/// Stores the People workspace's contact order.
	/// </summary>
	/// <remarks>
	/// The direction is saved separately so that the same field can be viewed in either order.
	/// </remarks>
	/// <param name="Field">Field to sort by.</param>
	/// <param name="Descending">Whether to reverse the order.</param>
	internal sealed record ContactSort (ContactSortField Field, bool Descending);

	/// <summary>
	/// Generates the serialization code for every type stored in settings.json, so preferences work without runtime reflection.
	/// </summary>
	/// <remarks>
	/// <see cref="Preferences.Get{T}"/> and <see cref="Preferences.Set{T}"/> only accept types listed here.
	/// </remarks>
	[JsonSourceGenerationOptions (PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, RespectRequiredConstructorParameters = true)]
	[JsonSerializable (typeof (bool))]
	[JsonSerializable (typeof (bool?))]
	[JsonSerializable (typeof (int))]
	[JsonSerializable (typeof (int?))]
	[JsonSerializable (typeof (long))]
	[JsonSerializable (typeof (long?))]
	[JsonSerializable (typeof (string))]
	[JsonSerializable (typeof (string[]))]
	[JsonSerializable (typeof (List<string>))]
	[JsonSerializable (typeof (Dictionary<string, string[]>))]
	[JsonSerializable (typeof (MailTypography))]
	[JsonSerializable (typeof (MailSignature[]))]
	[JsonSerializable (typeof (SavedSearch[]))]
	[JsonSerializable (typeof (FolderSortPreference.SavedSort))]
	[JsonSerializable (typeof (WindowDimensions))]
	[JsonSerializable (typeof (MessageColumnWidths))]
	[JsonSerializable (typeof (ContactSort))]
	[JsonSerializable (typeof (JsonObject))]
	[JsonSerializable (typeof (JsonArray))]
	internal sealed partial class PreferencesJson : JsonSerializerContext
	{
	}

	/// <summary>
	/// Stores the user-visible signature name and its formatted HTML fragment.
	/// </summary>
	/// <remarks>
	/// Within a sending account, a signature may be the default for new mail,
	/// for replies and forwards, for both, or for neither.
	/// </remarks>
	/// <param name="Name">The nonblank name, unique without regard to case among saved signatures.</param>
	/// <param name="Html">The body fragment, with embedded pictures referenced by content ID.</param>
	internal sealed record MailSignature (string Name, string Html)
	{
		/// <summary>
		/// Gets the embedded picture payloads referenced by <c>cid:</c> URLs in the HTML body.
		/// </summary>
		/// <value>The picture data stored with the fragment, or an empty array for a signature without images.</value>
		public ComposerPicture[] Pictures { get; init; } = [];

		/// <summary>
		/// Gets whether a new blank message from this account starts with this signature.
		/// </summary>
		/// <value>True to insert this signature in new mail without affecting replies or forwards.</value>
		public bool DefaultForNewMessages { get; init; }

		/// <summary>
		/// Gets whether replies and forwards start with this signature above the original message.
		/// </summary>
		/// <value>True to insert this signature in responses independently of the new-message default.</value>
		public bool DefaultForResponses { get; init; }
	}

	/// <summary>
	/// Reads and persists desktop preferences in a JSON settings file.
	/// </summary>
	/// <remarks>
	/// Most getters log unreadable settings and return defaults. <see cref="Signatures"/> instead reports
	/// invalid data so that editing the collection cannot silently discard saved signatures.
	/// Setters preserve unrelated keys and do not replace malformed JSON. Within <see cref="Update"/>,
	/// edits are kept in memory until the callback succeeds.
	/// </remarks>
	internal sealed class Preferences
	{
		readonly string path;
		JsonObject? batch;

		/// <summary>
		/// Gets or saves the automatic read policy independently of the preferred delay.
		/// </summary>
		/// <remarks>
		/// Older files used a delay of zero to disable automatic marking. An explicit mode takes precedence over that setting.
		/// </remarks>
		/// <value>The saved mode, or delayed marking unless the legacy delay disabled it.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned value is not a defined <see cref="AutoReadMode"/>.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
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
		/// Gets or saves whether the Unread filter requires an explicit command to mark a message as read.
		/// </summary>
		/// <value>True by default to keep displayed messages in the filtered list; false to honor <see cref="AutomaticRead"/>.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool KeepUnreadInFilter {
			get => Get<bool?> ("keepUnreadInFilter") ?? true;
			set => Set ("keepUnreadInFilter", value);
		}

		/// <summary>
		/// Gets or saves whether successful message moves, deletions and archives appear in the status bar.
		/// </summary>
		/// <value>True by default to show successful operations. Disabling confirmations does not suppress errors.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ShowActionConfirmations {
			get => Get<bool?> ("showActionConfirmations") ?? true;
			set => Set ("showActionConfirmations", value);
		}

		/// <summary>
		/// Gets the exact image hosts that may be contacted automatically, in display order.
		/// </summary>
		/// <remarks>
		/// Use <see cref="ChangeTrustedImageHosts"/> to persist edits. Changing the returned array only affects that snapshot.
		/// </remarks>
		/// <value>A case-insensitively sorted, distinct array without blank entries, or an empty array if no hosts are trusted.</value>
		internal string[] TrustedImageHosts => (Get<string[]> ("trustedImageHosts") ?? [])
			.Where (host => !string.IsNullOrWhiteSpace (host)).Distinct (StringComparer.OrdinalIgnoreCase).Order (StringComparer.OrdinalIgnoreCase).ToArray ();

		/// <summary>
		/// Gets the independent permissions for network lookups beyond contact photos.
		/// </summary>
		/// <value>Each lookup is disabled unless explicitly enabled.</value>
		internal (bool Bimi, bool Gravatar, bool Favicons) SenderPhotos =>
			(Get<bool> ("bimiLogos"), Get<bool> ("gravatarPhotos"), Get<bool> ("senderFavicons"));

		/// <summary>
		/// Updates only the specified image permissions, preserving unrelated changes made since the editor opened.
		/// </summary>
		/// <remarks>
		/// Host comparisons ignore case. A removal takes precedence if both sequences contain the same host.
		/// </remarks>
		/// <param name="added">Hosts newly approved by the user.</param>
		/// <param name="removed">Hosts whose automatic download permission was revoked.</param>
		/// <returns>The updated hosts in display order, with duplicate names removed.</returns>
		/// <exception cref="ArgumentNullException">
		/// <paramref name="added"/> or <paramref name="removed"/> is null.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the host list could not be written.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal string[] ChangeTrustedImageHosts (IEnumerable<string> added, IEnumerable<string> removed)
		{
			var comparer = StringComparer.OrdinalIgnoreCase;
			var hosts = TrustedImageHosts.Union (added, comparer).Except (removed, comparer).Order (comparer).ToArray ();

			Set ("trustedImageHosts", hosts);
			return hosts;
		}

		/// <summary>
		/// Gets or saves whether newly composed messages require S/MIME encryption by default.
		/// </summary>
		/// <value>True to start with encryption required; false by default. This does not select a recipient certificate.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool EncryptByDefault {
			get => Get<bool> ("encryptByDefault");
			set => Set ("encryptByDefault", value);
		}

		/// <summary>
		/// Gets or saves whether the composer may automatically encrypt when all recipients prefer encryption.
		/// </summary>
		/// <value>True to allow automatic OpenPGP encryption based on recipient preferences; false by default.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool AutoEncryptOpenPgp {
			get => Get<bool> ("autoEncryptOpenPgp");
			set => Set ("autoEncryptOpenPgp", value);
		}

		/// <summary>
		/// Gets or saves whether newly composed messages require an S/MIME digital signature by default.
		/// </summary>
		/// <value>True to request signing independently of encryption; false by default.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool SignByDefault {
			get => Get<bool> ("signByDefault");
			set => Set ("signByDefault", value);
		}

		/// <summary>
		/// Gets or saves the query syntax for folder searches across all accounts.
		/// </summary>
		/// <value>The syntax for interpreting search text, or Gmail syntax for a missing or unknown setting.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned value is not a supported search syntax.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal SearchSyntax SearchSyntax {
			get {
				var name = Get<string> ("searchSyntax");

				if (name == null)
					return SearchSyntax.Gmail;

				if (Enum.TryParse<SearchSyntax> (name, out var syntax) && Enum.IsDefined (syntax))
					return syntax;

				Trace.TraceWarning ("Unknown search syntax; using Gmail.");
				return SearchSyntax.Gmail;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("searchSyntax", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves whether starting a new search switches the folder pane to Refine results.
		/// </summary>
		/// <value>True by default. Refreshing the same search preserves the selected tab.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool AutoShowRefinements {
			get => Get<bool?> ("autoShowRefinements") ?? true;
			set => Set ("autoShowRefinements", value);
		}

		/// <summary>
		/// Gets or sets the expanded search sections by stable field name. Null uses the initial
		/// layout; an empty array keeps every section collapsed.
		/// </summary>
		internal string[]? ExpandedRefinements {
			get => Get<string[]> ("expandedRefinements");
			set => Set ("expandedRefinements", value);
		}

		/// <summary>
		/// Gets or sets whether background sync downloads small IMAP messages for offline search.
		/// </summary>
		/// <remarks>
		/// Disabled by default. Turning this off stops future batches without clearing cached messages.
		/// </remarks>
		internal bool DownloadForSearch {
			get => Get<bool?> ("downloadForSearch") ?? false;
			set => Set ("downloadForSearch", value);
		}

		/// <summary>
		/// Smallest automatic download budget per IMAP account, in MiB.
		/// </summary>
		internal const long MinimumSearchCacheMiB = 10;

		/// <summary>
		/// Largest whole MiB value representable by the cache's signed byte count.
		/// </summary>
		internal const long MaximumSearchCacheMiB = long.MaxValue >> 20;

		/// <summary>
		/// Gets or sets the space reserved for automatic offline search downloads per IMAP account.
		/// </summary>
		/// <remarks>
		/// Defaults to 100 MiB. The next download pass applies a smaller limit to existing automatic copies.
		/// </remarks>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The requested size is below 10 MiB or cannot be expressed as a signed byte count.
		/// </exception>
		internal long SearchCacheMiB {
			get {
				long size = Get<long?> ("searchCacheMiB") ?? 100;

				if (size is >= MinimumSearchCacheMiB and <= MaximumSearchCacheMiB)
					return size;

				Trace.TraceWarning ("Invalid offline search cache size; using 100 MiB.");
				return 100;
			}
			set {
				if (value is < MinimumSearchCacheMiB or > MaximumSearchCacheMiB)
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("searchCacheMiB", value);
			}
		}

		const string Magenta = "#FF00FF";

		/// <summary>
		/// Gets the highlight swatches shared by the composer and search settings, in row order.
		/// </summary>
		internal static IReadOnlyList<string> HighlightColors { get; } = [
			"#00FFFF", "#00FF00", "#FFFF00", "#FF8000", "#FF0000", "#FF00FF",
			"#80FFFF", "#80FF80", "#FFFF80", "#FFC080", "#FF8080", "#FF80FF",
			"#FFFFFF", "#CCCCCC", "#999999", "#666666", "#333333", "#000000"
		];

		/// <summary>
		/// Gets or saves the background color for matching text in the message list.
		/// </summary>
		/// <value>A highlight swatch, defaulting to magenta if the setting is missing or invalid.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned color is not in the highlight palette.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal string SearchHighlightColor {
			get {
				var color = Get<string> ("searchHighlightColor") ?? Magenta;

				if (HighlightColors.Contains (color))
					return color;

				Trace.TraceWarning ("Invalid search highlight color; using magenta.");
				return Magenta;
			}
			set {
				if (!HighlightColors.Contains (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("searchHighlightColor", value);
			}
		}

		/// <summary>
		/// Gets or saves the policy for incoming read-receipt requests.
		/// </summary>
		/// <value>The saved policy or <see cref="ReadReceiptPolicy.Ask"/> when missing or unrecognized.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned value is not a defined <see cref="ReadReceiptPolicy"/>.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal ReadReceiptPolicy ReadReceipts {
			get {
				var name = Get<string> ("readReceipts");

				if (name == null)
					return ReadReceiptPolicy.Ask;
				if (Enum.TryParse<ReadReceiptPolicy> (name, out var policy) && Enum.IsDefined (policy))
					return policy;
				Trace.TraceWarning ("Unknown read receipt policy; requiring confirmation.");
				return ReadReceiptPolicy.Ask;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));
				Set ("readReceipts", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves the time a single unread message must stay selected in delayed mode.
		/// </summary>
		/// <remarks>
		/// A legacy zero delay affects <see cref="AutomaticRead"/> but reads back here as five seconds.
		/// Changing the delay does not change an explicitly saved read mode.
		/// </remarks>
		/// <value>One through 86400 seconds. The default is five seconds.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned delay is less than one second or longer than one day.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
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
		/// Gets or saves the interface appearance.
		/// </summary>
		/// <value>The selected theme, or <see cref="AppearanceMode.System"/> to follow the desktop by default.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned value is not a defined <see cref="AppearanceMode"/>.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal AppearanceMode Appearance {
			get {
				var name = Get<string> ("appearance");

				if (name == null)
					return AppearanceMode.System;

				if (Enum.TryParse<AppearanceMode> (name, out var mode) && Enum.IsDefined (mode))
					return mode;

				Trace.TraceWarning ("Unknown appearance mode; following Windows.");
				return AppearanceMode.System;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("appearance", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves the interface accent independently of the current theme.
		/// </summary>
		/// <value>The chosen swatch, or blue for a missing, unrecognized or former Neutral choice.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned value is not a defined <see cref="AccentColorChoice"/>.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal AccentColorChoice AccentColor {
			get {
				var name = Get<string> ("accentColor");

				if (name is null)
					return AccentColorChoice.Blue;

				if (Enum.TryParse<AccentColorChoice> (name, out var color) && Enum.IsDefined (color))
					return color;

				Trace.TraceWarning ("Unknown accent color; using Blue.");
				return AccentColorChoice.Blue;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("accentColor", value.ToString ());
			}
		}

		/// <summary>
		/// Gets the date patterns offered in Settings, in display order with the default first.
		/// </summary>
		/// <value>The selectable format strings, excluding legacy patterns still accepted in saved settings.</value>
		internal static IReadOnlyList<string> ReceivedDatePatterns { get; } = ["yyyy-MM-dd", "M/d/yyyy", "M/d/yy", "dd-MMM-yy", "yy/MM/dd", "MM/dd/yy", "MM/dd/yyyy"];

		static bool IsSupportedDatePattern (string pattern)
		{
			// Earlier versions also offered two day-first formats.
			return pattern is "d/M/yyyy" or "d MMM yyyy" || ReceivedDatePatterns.Contains (pattern);
		}

		/// <summary>
		/// Gets or saves the full-date pattern for message-list rows outside the recent window.
		/// </summary>
		/// <remarks>
		/// The legacy patterns <c>d/M/yyyy</c> and <c>d MMM yyyy</c> remain valid even though the picker no longer offers them.
		/// </remarks>
		/// <value>The full date format, defaulting to <c>yyyy-MM-dd</c>.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned pattern is neither a <see cref="ReceivedDatePatterns"/> entry nor a supported legacy pattern.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal string ReceivedDatePattern {
			get {
				var pattern = Get<string> ("receivedDatePattern");

				if (pattern != null && !IsSupportedDatePattern (pattern)) {
					Trace.TraceWarning ("Unknown received date format; using year-month-day.");
					return ReceivedDatePatterns[0];
				}

				return pattern ?? ReceivedDatePatterns[0];
			}
			set {
				if (!IsSupportedDatePattern (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("receivedDatePattern", value);
			}
		}

		/// <summary>
		/// Gets or saves whether new Inbox arrivals show a desktop notification.
		/// </summary>
		/// <value>True to enable notifications independently of the taskbar envelope; false by default.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool DesktopMailNotifications {
			get => Get<bool> ("desktopMailNotifications");
			set => Set ("desktopMailNotifications", value);
		}

		/// <summary>
		/// Gets or saves the message-list grouping mode.
		/// </summary>
		/// <value>Flat conversations, indented threads or, by default, individual messages.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned value is not a defined <see cref="MessageGrouping"/>.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal MessageGrouping ListGrouping {
			get {
				var name = Get<string> ("messageGrouping");

				if (name == null)
					return MessageGrouping.None;

				if (Enum.TryParse<MessageGrouping> (name, out var grouping) && Enum.IsDefined (grouping))
					return grouping;

				Trace.TraceWarning ("Unknown message grouping; using an ungrouped list.");
				return MessageGrouping.None;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("messageGrouping", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves the reading-pane presentation independently of message-list order.
		/// </summary>
		/// <value>True by default to display the conversation, or false to show only the selected message.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ShowReaderConversation {
			get => Get<bool?> ("showReaderConversation") ?? true;
			set => Set ("showReaderConversation", value);
		}

		/// <summary>
		/// Gets or saves whether the newest message appears first in the conversation reader.
		/// </summary>
		/// <value>True by default for newest first; false for oldest first. The folder sort order is unaffected.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ReaderNewestOnTop {
			get => Get<bool?> ("readerNewestOnTop") ?? true;
			set => Set ("readerNewestOnTop", value);
		}

		/// <summary>
		/// Gets or saves whether the ungrouped, date-sorted message list shows day headings.
		/// </summary>
		/// <value>True to separate days with headings in supported layouts; false by default.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ShowDateHeaders {
			get => Get<bool> ("showDateHeaders");
			set => Set ("showDateHeaders", value);
		}

		/// <summary>
		/// Gets or saves whether message rows offer a button to toggle their read state.
		/// </summary>
		/// <value>True to offer Mark Read or Mark Unread according to the row's current state; false by default.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ShowReadQuickAction {
			get => Get<bool> ("showReadQuickAction");
			set => Set ("showReadQuickAction", value);
		}

		/// <summary>
		/// Gets or saves whether hovering over a message offers a folder picker for moving it.
		/// </summary>
		/// <value>True to expose Move on the row; false by default.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ShowMoveQuickAction {
			get => Get<bool> ("showMoveQuickAction");
			set => Set ("showMoveQuickAction", value);
		}

		/// <summary>
		/// Gets or saves whether the list offers a follow-up flag button. Existing flags remain visible.
		/// </summary>
		/// <value>True by default to allow flagging directly from the message row.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ShowFlagQuickAction {
			get => Get<bool?> ("showFlagQuickAction") ?? true;
			set => Set ("showFlagQuickAction", value);
		}

		/// <summary>
		/// Gets or saves whether hovering over a message offers the folder's Delete action.
		/// </summary>
		/// <value>True by default to expose Delete without opening the message.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ShowDeleteQuickAction {
			get => Get<bool?> ("showDeleteQuickAction") ?? true;
			set => Set ("showDeleteQuickAction", value);
		}

		/// <summary>
		/// Gets or saves whether hovering over a message offers the folder's Archive action.
		/// </summary>
		/// <value>True to offer Archive on eligible rows; false by default.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ShowArchiveQuickAction {
			get => Get<bool> ("showArchiveQuickAction");
			set => Set ("showArchiveQuickAction", value);
		}

		/// <summary>
		/// Gets or saves whether the folder pane shows favorite shortcuts, independently of their membership and order.
		/// </summary>
		/// <value>True by default to display Favorites, or false to hide the section without clearing it.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ShowFavorites {
			get => Get<bool?> ("showFavorites") ?? true;
			set => Set ("showFavorites", value);
		}

		/// <summary>
		/// Gets or saves whether to display sibling mailboxes alphabetically instead of in their custom order.
		/// </summary>
		/// <value>True for alphabetical order; false by default to use the saved order.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool SortFoldersAlphabetically {
			get => Get<bool> ("sortFoldersAlphabetically");
			set => Set ("sortFoldersAlphabetically", value);
		}

		/// <summary>
		/// Gets or saves whether a composer opens with the Bcc field visible even when it is empty.
		/// </summary>
		/// <value>True to reserve a Bcc row in every new composer; false by default.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool AlwaysShowBcc {
			get => Get<bool> ("alwaysShowBcc");
			set => Set ("alwaysShowBcc", value);
		}

		/// <summary>
		/// Gets or saves the HTML composer paste default, independent of explicit Paste menu choices.
		/// </summary>
		/// <value>The policy for ordinary paste, defaulting to <see cref="HtmlPasteMode.TextOnly"/>.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned value is not a defined <see cref="HtmlPasteMode"/>.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal HtmlPasteMode DefaultHtmlPaste {
			get {
				var name = Get<string> ("defaultHtmlPaste");

				if (name == null)
					return HtmlPasteMode.TextOnly;

				if (Enum.TryParse<HtmlPasteMode> (name, out var mode) && Enum.IsDefined (mode))
					return mode;

				Trace.TraceWarning ("Unknown HTML paste mode; using text only.");
				return HtmlPasteMode.TextOnly;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("defaultHtmlPaste", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves whether the composer shows the From selector even when its only account is selected.
		/// </summary>
		/// <value>True to keep the account selector visible; false by default.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool AlwaysShowFrom {
			get => Get<bool> ("alwaysShowFrom");
			set => Set ("alwaysShowFrom", value);
		}

		/// <summary>
		/// Gets or saves whether to offer a spelling review before sending or scheduling a message.
		/// </summary>
		/// <value>True to offer pre-send review; false by default. This is independent of typing suggestions.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool CheckSpellingBeforeSending {
			get => Get<bool> ("checkSpellingBeforeSending");
			set => Set ("checkSpellingBeforeSending", value);
		}

		/// <summary>
		/// Gets or saves whether to warn before sending a message that mentions an attachment but has none.
		/// </summary>
		/// <value>True to prompt for review when the attachment appears to be missing; false by default.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool WarnMissingAttachment {
			get => Get<bool> ("warnMissingAttachment");
			set => Set ("warnMissingAttachment", value);
		}

		/// <summary>
		/// Gets the cancellation periods offered for ordinary sends, in seconds.
		/// </summary>
		/// <value>Zero (off) followed by the available delays in ascending order.</value>
		internal static IReadOnlyList<int> UndoSendPeriods { get; } = [0, 5, 10, 20, 30];

		/// <summary>
		/// Gets or saves the time available to undo a send.
		/// </summary>
		/// <remarks>
		/// Changing this setting does not reschedule queued messages or affect Schedule Send.
		/// </remarks>
		/// <value>The delay in seconds, zero to send immediately, or ten by default.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned delay is not one of the supported cancellation periods.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal int UndoSendSeconds {
			get {
				int seconds = Get<int?> ("undoSendSeconds") ?? 10;

				if (UndoSendPeriods.Contains (seconds))
					return seconds;

				Trace.TraceWarning ("Invalid Undo Send delay; using ten seconds.");
				return 10;
			}
			set {
				if (!UndoSendPeriods.Contains (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("undoSendSeconds", value);
			}
		}

		/// <summary>
		/// Gets or saves whether typing a comma after a complete recipient commits it in the composer.
		/// </summary>
		/// <value>True by default to accept a comma as a recipient delimiter.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool UseCommaRecipientSeparator {
			get => Get<bool?> ("useCommaRecipientSeparator") ?? true;
			set => Set ("useCommaRecipientSeparator", value);
		}

		/// <summary>
		/// Gets or saves whether the subject appears before the sender in the message list, independently of sorting.
		/// </summary>
		/// <value>True for subject first, or false for the default sender-first display.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool SubjectFirst {
			get => Get<bool> ("subjectFirst");
			set => Set ("subjectFirst", value);
		}

		/// <summary>
		/// Gets or saves whether People list rows display the family name before the given name.
		/// </summary>
		/// <value>True for family name first; false by default. This does not change the contact sort field.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ContactLastNameFirst {
			get => Get<bool> ("contactLastNameFirst");
			set => Set ("contactLastNameFirst", value);
		}

		/// <summary>
		/// Gets or saves the reading pane action after a successful single-message move or deletion.
		/// </summary>
		/// <value>The neighboring row to open, or <see cref="AfterMove.None"/> to leave the reader empty by default.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned value is not a defined <see cref="AfterMove"/> action.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal AfterMove AfterMovingMessage {
			get {
				var name = Get<string> ("afterMovingMessage");

				if (name == null)
					return AfterMove.None;

				if (Enum.TryParse<AfterMove> (name, out var action) && Enum.IsDefined (action))
					return action;

				Trace.TraceWarning ("Unknown after-move action; leaving the reader empty.");
				return AfterMove.None;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("afterMovingMessage", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves the placement and number of lines used for message previews.
		/// </summary>
		/// <value>The chosen layout, defaulting to <see cref="PreviewLayout.PaneBased"/>.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned value is not a defined <see cref="PreviewLayout"/>.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal PreviewLayout ListPreviewLayout {
			get {
				var name = Get<string> ("listPreviewLayout");

				if (name == null)
					return PreviewLayout.PaneBased;

				if (Enum.TryParse<PreviewLayout> (name, out var layout) && Enum.IsDefined (layout))
					return layout;

				Trace.TraceWarning ("Unknown preview layout; using pane-based previews.");
				return PreviewLayout.PaneBased;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("listPreviewLayout", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves the message list's leading visual independently of photo-provider consent.
		/// </summary>
		/// <value>The chosen visual, defaulting to <see cref="SenderDisplay.SenderImages"/>.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned value is not a defined <see cref="SenderDisplay"/>.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal SenderDisplay ListSenderDisplay {
			get {
				var name = Get<string> ("listSenderDisplay");

				if (name == null)
					return SenderDisplay.SenderImages;

				if (Enum.TryParse<SenderDisplay> (name, out var display) && Enum.IsDefined (display))
					return display;

				Trace.TraceWarning ("Unknown sender display; using sender images.");
				return SenderDisplay.SenderImages;
			}
			set {
				if (!Enum.IsDefined (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("listSenderDisplay", value.ToString ());
			}
		}

		/// <summary>
		/// Gets or saves whether desktop mail alerts play the Windows new mail sound.
		/// </summary>
		/// <value>True to request sound when showing an alert; false for silent alerts by default.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool PlayMailSound {
			get => Get<bool> ("playMailSound");
			set => Set ("playMailSound", value);
		}

		/// <summary>
		/// Gets or saves whether new Inbox arrivals show a taskbar envelope.
		/// </summary>
		/// <value>True by default to request the badge independently of desktop notifications.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool TaskbarEnvelope {
			get => Get<bool?> ("taskbarEnvelope") ?? true;
			set => Set ("taskbarEnvelope", value);
		}

		/// <summary>
		/// Gets the clock patterns offered for recent message-list timestamps in display order.
		/// </summary>
		/// <value>The supported 24-hour and 12-hour formats, with and without a leading zero.</value>
		internal static IReadOnlyList<string> ReceivedTimePatterns { get; } = ["HH:mm", "H:mm", "h:mm tt", "hh:mm tt"];

		/// <summary>
		/// Gets or saves the recent timestamp pattern, honoring the old clock preference until a pattern is selected.
		/// </summary>
		/// <remarks>
		/// If no pattern is saved, the former 24-hour preference selects <c>HH:mm</c>. An unrecognized
		/// saved pattern always falls back to <c>h:mm tt</c>.
		/// </remarks>
		/// <value>A format from <see cref="ReceivedTimePatterns"/>, defaulting to <c>h:mm tt</c>.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned pattern is not in <see cref="ReceivedTimePatterns"/>.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal string ReceivedTimePattern {
			get {
				var pattern = Get<string> ("receivedTimePattern");

				if (pattern == null)
					return Get<bool> ("use24HourTime") ? "HH:mm" : "h:mm tt";

				if (ReceivedTimePatterns.Contains (pattern))
					return pattern;

				Trace.TraceWarning ("Unknown received time format; using the default 12-hour clock.");
				return "h:mm tt";
			}
			set {
				if (!ReceivedTimePatterns.Contains (value))
					throw new ArgumentOutOfRangeException (nameof (value));

				Set ("receivedTimePattern", value);
			}
		}

		/// <summary>
		/// Gets or saves the density of message and folder rows.
		/// </summary>
		/// <value>The selected preset or <see cref="ListDensity.Medium"/> when missing or unknown.</value>
		/// <exception cref="ArgumentOutOfRangeException">
		/// The assigned value is not a defined <see cref="ListDensity"/>.
		/// </exception>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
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
		/// Preferences backed by the current user's Doodle Mail settings file in local application data.
		/// </summary>
		internal static readonly Preferences User = new Preferences (Path.Combine (
			Environment.GetFolderPath (Environment.SpecialFolder.LocalApplicationData), "DoodleMail", "settings.json"));
		static readonly JsonSerializerOptions options = PreferencesJson.Default.Options;

		static JsonTypeInfo<T> TypeInfo<T> ()
		{
			return (JsonTypeInfo<T>) options.GetTypeInfo (typeof (T));
		}

		/// <summary>
		/// Gets or sets the fallback typography for this installation, without changing saved preferences.
		/// </summary>
		/// <value>The in-memory defaults used when <see cref="Typography"/> cannot load a valid pair of fonts.</value>
		internal MailTypography DefaultTypography { get; set; } = MailTypography.CreateDefault ([]);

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
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal MailTypography Typography {
			get {
				var saved = Get<MailTypography> ("mailTypography");

				if (saved == null)
					return DefaultTypography;

				if (saved.Reading?.IsValid == true && saved.Composing?.IsValid == true)
					return saved;

				Trace.TraceWarning ("Invalid mail font preference; using the default fonts.");

				return DefaultTypography;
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
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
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

		/// <summary>
		/// Gets or sets whether typing a space after an English ordinal superscripts its suffix in rich text.
		/// </summary>
		/// <value>True by default to raise suffixes such as the <c>st</c> in <c>1st</c>.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool SuperscriptOrdinals {
			get => Get<bool?> ("superscriptOrdinals") ?? true;
			set => Set ("superscriptOrdinals", value);
		}

		/// <summary>
		/// Gets or sets whether typing two hyphens inserts an em dash in either message body editor.
		/// </summary>
		/// <value>True by default to substitute the dash; false to keep the two typed characters.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ReplaceHyphens {
			get => Get<bool?> ("replaceHyphens") ?? true;
			set => Set ("replaceHyphens", value);
		}

		/// <summary>
		/// Gets or sets whether a typed space converts common fractions to single characters in either body editor.
		/// </summary>
		/// <value>True by default to substitute fraction glyphs; false to preserve the digits and slash.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool ReplaceFractions {
			get => Get<bool?> ("replaceFractions") ?? true;
			set => Set ("replaceFractions", value);
		}

		/// <summary>
		/// Gets or sets whether a typed bullet marker and space start a list in the HTML composer.
		/// </summary>
		/// <value>True by default to turn a recognized marker into a bulleted list item.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool AutomaticBullets {
			get => Get<bool?> ("automaticBullets") ?? true;
			set => Set ("automaticBullets", value);
		}

		/// <summary>
		/// Gets or sets whether typing "1." and a space starts a numbered list in the HTML composer.
		/// </summary>
		/// <value>True by default to start a numbered list; false to keep the typed number and punctuation.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool AutomaticNumbering {
			get => Get<bool?> ("automaticNumbering") ?? true;
			set => Set ("automaticNumbering", value);
		}

		/// <summary>
		/// Gets or sets whether pressing Enter after three hyphens creates a divider in HTML mail.
		/// </summary>
		/// <value>True by default to insert a horizontal rule rather than retain the hyphens.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool AutomaticLines {
			get => Get<bool?> ("automaticLines") ?? true;
			set => Set ("automaticLines", value);
		}

		/// <summary>
		/// Gets or sets whether typed emoji names show suggestions in either body editor.
		/// </summary>
		/// <value>True by default to display matching emoji as the user types.</value>
		/// <exception cref="IOException">
		/// The settings file is malformed or the new value could not be saved.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal bool SuggestEmoji {
			get => Get<bool?> ("suggestEmoji") ?? true;
			set => Set ("suggestEmoji", value);
		}

		JsonObject Load ()
		{
			if (batch != null)
				return batch;

			try {
				// Unlike File.Exists, Attributes distinguishes a missing file from an access error.
				if ((int) new FileInfo (path).Attributes == -1)
					return new JsonObject ();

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
		/// Gets or replaces the original shared list used by local drafts and accounts without their own list.
		/// </summary>
		internal MailSignature[] Signatures {
			get => GetSignatures (null);
			set => SetSignatures (null, value);
		}

		static string SignatureKey (Guid? account)
		{
			return account.HasValue ? $"signatures:{account:N}" : "signatures";
		}

		/// <summary>
		/// Gives a newly added account its own editable new-mail signature with an inline mascot.
		/// </summary>
		/// <remarks>
		/// The caller owns the PNG stream. An existing list, including one the user emptied, is never replaced.
		/// </remarks>
		internal void InitializeSignatures (Guid account, Stream image)
		{
			Update (edit => {
				if (edit.Load ().ContainsKey (SignatureKey (account)))
					return;

				var picture = ComposerPicture.Read (Guid.NewGuid (), image, "the-dood.png");
				var html = "<table border=\"0\" cellpadding=\"0\" cellspacing=\"0\"><tr>" +
					$"<td valign=\"middle\" style=\"padding-right:8px\"><img src=\"cid:{picture.ContentId}\" width=\"32\" height=\"32\" alt=\"\" style=\"display:block\"></td>" +
					"<td valign=\"middle\">Special delivery from <strong>The Dood</strong><br>" +
					"<small>Sent by <a href=\"https://doodlemail.app\">Doodle Mail</a></small></td></tr></table>";

				edit.SetSignatures (account, [new MailSignature ("The Dood", html) {
					DefaultForNewMessages = true, Pictures = [picture]
				}]);
			});
		}

		/// <summary>
		/// Saves the account's signatures and defaults, or removes its settings when the account is deleted.
		/// </summary>
		/// <remarks>
		/// An empty array explicitly disables all signatures. A null account selects the original shared list.
		/// </remarks>
		internal void SetSignatures (Guid? account, MailSignature[]? signatures)
		{
			Set (SignatureKey (account), signatures);
		}

		/// <summary>
		/// Reads signatures for a sending account, falling back to the shared list for existing profiles.
		/// </summary>
		/// <remarks>
		/// A missing collection is empty. Do not treat unreadable saved signatures as an empty collection that can be overwritten.
		/// Validation occurs on read. Names must be unique ignoring case, and each kind of message
		/// can have at most one default signature.
		/// </remarks>
		/// <param name="account">The sending account, or null for the original shared list.</param>
		/// <returns>The signatures in saved order, including the picture payloads for each HTML fragment.</returns>
		/// <exception cref="IOException">
		/// The settings file cannot be read or written, or saved signatures contain invalid data,
		/// duplicate names, unsupported pictures or conflicting defaults.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal MailSignature[] GetSignatures (Guid? account)
		{
			try {
				var settings = Load ();
				var saved = settings[SignatureKey (account)] ?? settings["signatures"];
				var signatures = saved?.Deserialize (PreferencesJson.Default.MailSignatureArray) ?? [];
				var names = new HashSet<string> (StringComparer.OrdinalIgnoreCase);

				foreach (var signature in signatures) {
					if (signature == null || string.IsNullOrWhiteSpace (signature.Name) || string.IsNullOrEmpty (signature.Html) || !names.Add (signature.Name))
						throw new IOException ("Invalid saved signatures.");

					if (signature.Pictures == null || signature.Pictures.Any (p => p == null || p.Bytes is not { Length: > 0 and <= ComposerPicture.MaxBytes } ||
						p.Subtype is not ("png" or "jpeg" or "gif")))
						throw new IOException ("Invalid saved signature picture.");
				}

				if (signatures.Count (s => s.DefaultForNewMessages) > 1)
					throw new IOException ("Multiple signatures are marked as the default for new messages.");

				if (signatures.Count (s => s.DefaultForResponses) > 1)
					throw new IOException ("Multiple signatures are marked as the default for replies and forwards.");

				return signatures;
			} catch (JsonException ex) {
				throw new IOException ("Cannot read saved signatures.", ex);
			}
		}

		static bool ValidSearch (SavedSearch? search)
		{
			return search != null && !string.IsNullOrWhiteSpace (search.Name) && !string.IsNullOrWhiteSpace (search.Text) &&
				!string.IsNullOrWhiteSpace (search.Anchor) && Enum.IsDefined (search.Syntax) && Enum.IsDefined (search.Area.Scope) &&
				Enum.IsDefined (search.Filter) && Enum.IsDefined (search.Field) &&
				(search.Shortcut == 0 || (search.Pinned && search.Shortcut is >= 1 and <= 9));
		}

		/// <summary>
		/// Gets the saved search definitions, with case-insensitively unique names.
		/// </summary>
		/// <exception cref="IOException">
		/// The file cannot be read or the saved searches are malformed. Do not overwrite them.
		/// </exception>
		internal SavedSearch[] SavedSearches {
			get {
				try {
					if (!Load ().TryGetPropertyValue ("savedSearches", out var node))
						return [];

					var searches = node?.Deserialize (PreferencesJson.Default.SavedSearchArray) ?? throw new IOException ("Invalid saved searches.");
					var names = new HashSet<string> (StringComparer.OrdinalIgnoreCase);
					var shortcuts = new HashSet<int> ();

					foreach (var search in searches) {
						if (!ValidSearch (search) || !names.Add (search.Name) || (search.Shortcut != 0 && !shortcuts.Add (search.Shortcut)))
							throw new IOException ("Invalid saved searches.");
					}

					return searches;
				} catch (JsonException ex) {
					throw new IOException ("Cannot read saved searches.", ex);
				}
			}
		}

		/// <summary>
		/// Adds a validated search to the latest settings without replacing another search of the same name.
		/// </summary>
		/// <exception cref="ArgumentException">
		/// The search is incomplete or the name is already in use.
		/// </exception>
		internal void AddSavedSearch (SavedSearch search)
		{
			if (!ValidSearch (search))
				throw new ArgumentException ("A saved search requires a name, query and valid scope.");

			search = search with { Name = search.Name.Trim () };

			Update (edit => {
				var searches = edit.SavedSearches;

				if (searches.Any (item => item.Name.Equals (search.Name, StringComparison.OrdinalIgnoreCase)))
					throw new ArgumentException ("A saved search already has this name.");

				if (search.Shortcut != 0 && searches.Any (item => item.Shortcut == search.Shortcut))
					throw new ArgumentException ("Another smart folder already uses this shortcut.");

				edit.Set<SavedSearch[]> ("savedSearches", [.. searches, search]);
			});
		}

		/// <summary>
		/// Pins or unpins an unchanged saved search, reserving its shortcut only while pinned.
		/// </summary>
		/// <param name="search">The exact definition shown when the menu opened.</param>
		/// <param name="pinned">Whether to show the search under Smart Folders.</param>
		/// <param name="shortcut">An unused digit from 1 to 9, or zero to release the shortcut.</param>
		internal void SetSmartFolder (SavedSearch search, bool pinned, int shortcut = 0)
		{
			var changed = search with { Pinned = pinned, Shortcut = shortcut };

			if (!ValidSearch (changed))
				throw new ArgumentException ("Invalid smart folder shortcut.");

			Update (edit => {
				var searches = edit.SavedSearches;
				int index = Array.IndexOf (searches, search);

				if (index < 0)
					throw new IOException ("The saved search was changed or deleted. Reopen the saved searches menu.");

				if (shortcut != 0 && searches.Any (item => item != search && item.Shortcut == shortcut))
					throw new ArgumentException ("Another smart folder already uses this shortcut.");

				searches[index] = changed;
				edit.Set ("savedSearches", searches);
			});
		}

		/// <summary>
		/// Removes only the confirmed definition, leaving mail and other saved searches untouched.
		/// </summary>
		internal void RemoveSavedSearch (SavedSearch search)
		{
			Update (edit => {
				var searches = edit.SavedSearches.ToList ();

				if (!searches.Remove (search))
					throw new IOException ("The saved search was changed or deleted. Reopen the saved searches menu.");

				edit.Set ("savedSearches", searches.ToArray ());
			});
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
		/// <exception cref="NotSupportedException">
		/// The key has a value but <see cref="PreferencesJson"/> has no metadata for <typeparamref name="T"/>.
		/// </exception>
		internal T? Get<T> (string key)
		{
			try {
				return Load ()[key] is { } value ? value.Deserialize (TypeInfo<T> ()) : default;
			} catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) {
				Trace.TraceWarning ("Cannot read Doodle Mail setting {0}: {1}", key, ex.Message);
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
		/// <exception cref="NotSupportedException">
		/// A non-null value requires serialization metadata not provided by <see cref="PreferencesJson"/>.
		/// </exception>
		/// <exception cref="IOException">
		/// Existing settings are malformed or a file operation failed.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal void Set<T> (string key, T value)
		{
			if (batch == null) {
				Update (edit => edit.Set (key, value));
				return;
			}

			if (value is null)
				batch.Remove (key);
			else
				batch[key] = JsonSerializer.SerializeToNode (value, TypeInfo<T> ());
		}

		/// <summary>
		/// Applies a group of edits to the latest settings in memory and replaces the file only if all edits succeed.
		/// </summary>
		/// <remarks>
		/// Use the supplied preferences instance for all reads and writes in the callback. Its setters
		/// update the same JSON object without writing the file. If the callback throws, the exception
		/// propagates and the pending changes are not written.
		/// </remarks>
		/// <param name="change">A synchronous callback that edits the temporary preferences instance.</param>
		/// <exception cref="IOException">
		/// The existing JSON is malformed, or the settings file cannot be read or replaced.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the settings file or its directory was denied.
		/// </exception>
		internal void Update (Action<Preferences> change)
		{
			JsonObject settings;

			try {
				settings = Load ();
			} catch (JsonException ex) {
				throw new IOException ("Cannot update malformed settings.json; the file has been preserved.", ex);
			}

			var edit = new Preferences (path) { batch = settings, DefaultTypography = DefaultTypography };

			change (edit);
			settings.Remove ("threaded");
			settings.Remove ("indentConversations");

			var directory = Path.GetDirectoryName (path)!;

			Directory.CreateDirectory (directory);

			var temporary = Path.Combine (directory, Path.GetRandomFileName ());
			var file = new FileStream (temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);

			try {
				using (file)
					JsonSerializer.Serialize (file, settings, PreferencesJson.Default.JsonObject);

				File.Move (temporary, path, true);
			} finally {
				File.Delete (temporary);
			}
		}
	}
}
