// SPDX-License-Identifier: GPL-3.0-only

using System.Collections.Frozen;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using DoodleMail.Desktop.Web;
using DoodleMail.Storage;
using MimeKit;
using MimeKit.Cryptography;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Describes the reading pane while no message is selected.
	/// </summary>
	internal enum ReaderPrompt
	{
		SelectMessage,
		Searching,
		NoMatches
	}

	/// <summary>
	/// Pairs a conversation summary with its optional search status and source path.
	/// </summary>
	internal sealed record ReaderCard (IFolderEntry Entry, string? Label)
	{
		/// <summary>
		/// Gets the preview and receipt date without loading the message body.
		/// </summary>
		public IMessageListItem Item => (IMessageListItem) Entry;
	}

	/// <summary>
	/// Displays message headers, body content, and attachments.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The native browser displays a sandboxed message document containing only in-memory images. External
	/// pictures require approval before the app downloads them; the browser never contacts the sender's site.
	/// </para>
	/// <para>
	/// The frame's sandbox forbids scripts and popups. Its policy also blocks scripts and external resources.
	/// Trusted host code can read the frame's selection without granting message markup access to the script bridge.
	/// </para>
	/// </remarks>
	public partial class MessageReaderView : UserControl
	{
		volatile FrozenSet<string> trusted = Preferences.User.TrustedImageHosts.ToFrozenSet (StringComparer.OrdinalIgnoreCase);
		HtmlView? browser;
		Action? presentMessage;
		Action? renderEnded;
		readonly Cursor? linkCursor = OperatingSystem.IsLinux () ? new Cursor (StandardCursorType.Hand) : null;
		Point? pendingHover;
		bool readingHover, enterDown;
		readonly string? browserError;
		/// <summary>
		/// Tracks image permissions, pending downloads and retained bytes for one reader message.
		/// </summary>
		/// <remarks>
		/// Expanded conversation cards keep their own state so a one-time download request
		/// does not apply to other messages from the same host.
		/// </remarks>
		sealed class PictureState
		{
			/// <summary>
			/// Prepared markup and its message-local mapping from opaque image keys to remote destinations.
			/// </summary>
			internal readonly MessageContent Content;
			/// <summary>
			/// Embedded pictures and successfully downloaded images approved for this message only.
			/// </summary>
			internal readonly Dictionary<string, ReaderImage> Images;
			/// <summary>
			/// Cancellation source owned by the active batch of image downloads, or null while idle.
			/// </summary>
			internal CancellationTokenSource? Loading;
			/// <summary>
			/// True until the first download pass checks which remote pictures may load automatically.
			/// </summary>
			internal bool AwaitingAutomaticDownload = true;
			/// <summary>
			/// Records one-time user approval for this message.
			/// </summary>
			internal bool Requested;
			/// <summary>
			/// After the active batch, download all remaining images (true), recheck permissions (false), or do nothing (null).
			/// </summary>
			internal bool? QueuedDownload;
			/// <summary>
			/// Total bytes of retained remote images counted against this message's download limit, excluding embedded images.
			/// </summary>
			internal int Bytes;
			/// <summary>
			/// Download or permission error shown in the picture banner, or an empty string when there is none.
			/// </summary>
			internal string Status = string.Empty;

			/// <summary>
			/// Starts with only the embedded images; no request is made by constructing this state.
			/// </summary>
			/// <remarks>
			/// The image dictionary is copied so later downloads can be added without changing
			/// the original MIME rendering. Embedded image byte arrays are shared.
			/// </remarks>
			/// <param name="content">Prepared message containing the initial images and candidate remote URLs.</param>
			internal PictureState (MessageContent content)
			{
				Content = content;
				Images = new Dictionary<string, ReaderImage> (content.Images);
			}

			/// <summary>
			/// Checks whether to offer a one-time download for this message.
			/// </summary>
			/// <remarks>
			/// The first banner is rendered before automatic downloads start. Hide the prompt for trusted
			/// images until that attempt finishes, then allow a retry if any are still missing.
			/// </remarks>
			/// <param name="trusted">The domains currently allowed to load images automatically.</param>
			/// <returns>True if a missing image needs permission or can be retried.</returns>
			internal bool CanDownloadImages (IReadOnlySet<string> trusted)
			{
				bool automatic = AwaitingAutomaticDownload || Loading != null;

				return !Requested && Content.RemoteImages.Any (image => !Images.ContainsKey (image.Key) &&
					(!automatic || !ImageDomains.IsTrusted (trusted, image.Value.IdnHost)));
			}
		}

		PictureState? pictures;
		readonly Dictionary<(Guid, long), PictureState> conversationPictures = [];
		sealed record CardDetails (string Markup, IReadOnlyList<ReaderSignature> Signatures, string? Encryption, bool Locked, bool BodyOnly,
			IReadOnlyList<ReaderAttachment> Attachments, Func<string, Task<Stream>>? AttachmentSource, Task<MessageAuthentication?> Authentication);
		readonly HashSet<(Guid? Account, Guid Message)> dismissedWarnings = [];
		readonly Lazy<DkimDnsResolver> authenticationDns = new Lazy<DkimDnsResolver> ();
		CancellationTokenSource? authenticating;
		(Guid? Account, Guid Message)? warningKey;
		CardDetails? currentDetails;
		Func<Task<Stream>>? originalSource;
		CancellationTokenSource? unlocking;
		MessageHeaders? lockedHeaders;
		ActionTiming? rendering;
		string? html;
		bool plainText;
		bool documentVisible;
		bool fullMessageOnScreen;
		int zoomPercent = 100;
		string? address;
		string? loadedAddress;
		readonly SenderBadge badge = new SenderBadge ();
		readonly Dictionary<string, IFolderEntry> cardEntries = new Dictionary<string, IFolderEntry> ();
		sealed record ExpandedCard (string Frame, MessageHeaders Headers, Func<Task<Stream>> Source, CardDetails Details, ReadOnlyMemory<char> BodyMarkup);
		readonly Dictionary<(Guid, long), ExpandedCard> expandedFrames = new Dictionary<(Guid, long), ExpandedCard> ();
		IFolderEntry? currentCard;
		string? currentFrame;
		bool currentExpanded;
		bool sharedDocument;
		((Guid, long) Key, int Top)? expansionAnchor;
		string? previousCardToken, stagedAddress;
		string? readerIcons;

		/// <summary>
		/// Signals a change in the availability of the original message.
		/// </summary>
		/// <remarks>
		/// The host can reevaluate message actions when the reader shows a preview, notice, or full message.
		/// </remarks>
		internal event Action? OriginalChanged;

		/// <summary>
		/// Requests opening one conversation member without expanding the message list.
		/// </summary>
		internal event Action<IFolderEntry>? CardOpened;

		/// <summary>
		/// Requests expansion, cancellation or dismissal of the selected search result's conversation.
		/// </summary>
		internal event Action? SearchContextRequested;

		void OnSearchContext (object? sender, RoutedEventArgs e)
		{
			SearchContextRequested?.Invoke ();
		}

		/// <summary>
		/// Shows the available conversation action and progress or match count. A null action hides the bar.
		/// </summary>
		internal void SetSearchContext (string? action, string? status = null)
		{
			SearchContextBar.IsVisible = action != null;
			SearchContextButton.Content = action;
			SearchContextStatus.Text = status;
		}

		/// <summary>
		/// Requests a response to the message currently open in the reader.
		/// </summary>
		internal event Action<ResponseKind, IFolderEntry?>? CardResponse;

		/// <summary>
		/// Requests contact details for the selected header mailbox in its message's account context.
		/// </summary>
		internal event Action<Guid?, MailboxAddress>? RecipientSelected;

		/// <summary>
		/// Enables response commands only while the host can use the active message's original source.
		/// </summary>
		/// <param name="enabled">True to allow reply and forward actions in both native and web card controls.</param>
		internal void SetCardResponsesEnabled (bool enabled)
		{
			CardResponses.IsEnabled = enabled;
			if (sharedDocument && IsDocumentVisible)
				browser!.ExecuteScript ($"window.enableResponses({ScriptJson.Value (enabled)});");
		}

		void OnOpenCard (object? sender, RoutedEventArgs e)
		{
			if (sender is Button { DataContext: ReaderCard card })
				CardOpened?.Invoke (card.Entry);
		}

		/// <summary>
		/// Opens a summary source or scrolls the active card back into view without reloading it.
		/// </summary>
		internal void RevealConversationCard (IFolderEntry entry)
		{
			if (VisibleCard is not { } active || ConversationRow.Key (active) != ConversationRow.Key (entry)) {
				CardOpened?.Invoke (entry);
				return;
			}

			currentExpanded = true;
			RememberCard ();
			UpdateConversationSurface (true);
			VisibleMessageChanged?.Invoke ();
		}

		void OnCardReply (object? sender, RoutedEventArgs e)
		{
			CardResponse?.Invoke (sender == CardForwardInline ? ResponseKind.Forward : sender == CardForwardAttachment ? ResponseKind.ForwardAttachment :
				sender == CardReplyAll ? ResponseKind.ReplyAll : ResponseKind.Reply, null);
		}

		void OnCardForwardMenu (object? sender, RoutedEventArgs e)
		{
			CardForward.ContextMenu?.Open (CardForward);
		}

		/// <summary>
		/// Shows summary cards around the active document; passing no subject restores single-message mode.
		/// </summary>
		/// <remarks>
		/// The two card sequences are captured immediately. When an already visible message joins
		/// a conversation, its rendered frame and picture state can be retained without reloading the body.
		/// </remarks>
		/// <param name="subject">Conversation heading, or null to show the individual message subject.</param>
		/// <param name="before">Entries above the active message in display order, or null for none.</param>
		/// <param name="after">Entries below the active message in display order, or null for none.</param>
		/// <param name="selected">The active folder membership, or null if no card is selected.</param>
		/// <param name="matches">Display keys of search matches, or null outside search expansion.</param>
		internal void SetConversation (string? subject, IEnumerable<IFolderEntry>? before, IEnumerable<IFolderEntry>? after, IFolderEntry? selected = null,
			IReadOnlySet<(Guid, long)>? matches = null)
		{
			bool changed = selected == null || currentCard == null || ConversationRow.Key (currentCard) != ConversationRow.Key (selected);

			if (changed || subject == null)
				currentExpanded = true;

			bool joiningConversation = !changed && subject != null && !ConversationSubject.IsVisible && IsDocumentVisible;

			currentCard = selected;
			ConversationSubject.Text = subject;
			Subject.IsVisible = subject == null;
			ConversationSubject.IsVisible = subject != null;

			if (joiningConversation && selected != null) {
				RememberCard ();

				if (pictures != null && pictures.Content.RemoteImages.Count > 0)
					conversationPictures[ConversationRow.Key (selected)] = pictures;
			}

			SearchCardLabel.Text = selected == null ? null : CardLabel (selected, matches);
			SearchCardLabel.IsVisible = SearchCardLabel.Text != null;
			PrecedingCards.ItemsSource = before?.Select (entry => new ReaderCard (entry, CardLabel (entry, matches))).ToArray ();
			ConversationCards.ItemsSource = after?.Select (entry => new ReaderCard (entry, CardLabel (entry, matches))).ToArray ();

			if (!changed || selected == null || !PageVisible)
				UpdateConversationSurface (joiningConversation && matches != null);

			VisibleMessageChanged?.Invoke ();
		}

		static string? CardLabel (IFolderEntry entry, IReadOnlySet<(Guid, long)>? matches)
		{
			if (matches == null)
				return null;

			string label = matches.Contains (ConversationRow.Key (entry)) ? "Match" : "Context";

			return entry is SearchHit hit ? $"{label} · {hit.Path}" : label;
		}

		/// <summary>
		/// Releases expanded message bodies when leaving their folder conversation.
		/// </summary>
		internal void ForgetExpandedCards ()
		{
			expansionAnchor = null;
			previousCardToken = null;

			foreach (var state in conversationPictures.Values)
				state.Loading?.Cancel ();

			conversationPictures.Clear ();
			expandedFrames.Clear ();
		}

		/// <summary>
		/// Gets the original stream factory for a still-expanded conversation member.
		/// </summary>
		/// <remarks>
		/// Lookup does not open the source. The caller must dispose each stream obtained from the factory.
		/// </remarks>
		/// <param name="entry">Folder entry identifying the requested card by membership key.</param>
		/// <returns>The asynchronous stream factory, or null if no expanded frame is retained for the entry.</returns>
		internal Func<Task<Stream>>? CardSource (IFolderEntry entry)
		{
			return expandedFrames.GetValueOrDefault (ConversationRow.Key (entry))?.Source;
		}

		/// <summary>
		/// Captures the shareable body of the exact message being replied to, not a later reader selection.
		/// </summary>
		/// <returns>The sanitized fragment without headers, or empty for missing or encrypted bodies.</returns>
		internal ReadOnlyMemory<char> ReplyBody (IFolderEntry? card)
		{
			if (card == null)
				return VisibleMessage?.BodyMarkup ?? default;

			return expandedFrames.GetValueOrDefault (ConversationRow.Key (card))?.BodyMarkup ?? default;
		}

		/// <summary>
		/// Gets the message whose body can be retained when a folder refresh changes only its grouping.
		/// </summary>
		/// <value>The current folder entry, or null if there is no active card or the document is not visible.</value>
		internal IFolderEntry? VisibleCard {
			get { return IsDocumentVisible ? currentCard : null; }
		}

		void RememberCard ()
		{
			if (ConversationSubject.IsVisible && currentCard != null && currentFrame != null && originalSource != null && currentDetails != null && ReaderAvatar.Content is MessageHeaders fields)
				expandedFrames[ConversationRow.Key (currentCard)] = new ExpandedCard (currentFrame, fields, originalSource, currentDetails,
					pictures?.Content.BodyMarkup ?? default);
		}

		string FormatCard (IFolderEntry entry, string token, string? label, HeaderAddresses? addresses, string? frame, string? details = null)
		{
			var item = (IMessageListItem) entry;
			var culture = CultureInfo.CurrentCulture;
			var name = (string) badge.Convert (entry, typeof (string), null, culture)!;
			var initials = (string) badge.Convert (entry, typeof (string), "initials", culture)!;
			var brush = (ISolidColorBrush) badge.Convert (entry, typeof (IBrush), "background", culture)!;
			string? activeDetailsOwner = token == "active" && currentDetails != null ? CardToken (entry) : null;

			cardEntries.Add (token, entry);

			return ReaderDocument.Card (token, name, initials, $"#{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}",
				item.Received?.ToString ("g", culture) ?? string.Empty, item.Preview, addresses, frame, details, activeDetailsOwner, label);
		}

		string FormatCards (ItemsControl strip)
		{
			var markup = new System.Text.StringBuilder ();

			foreach (var card in strip.Items.OfType<ReaderCard> ()) {
				var entry = card.Entry;
				var expanded = expandedFrames.GetValueOrDefault (ConversationRow.Key (entry));

				markup.Append (FormatCard (entry, CardToken (entry), card.Label, expanded?.Headers.Addresses, expanded?.Frame, expanded?.Details.Markup));
			}

			return markup.ToString ();
		}

		static string CardToken (IFolderEntry entry)
		{
			var key = ConversationRow.Key (entry);

			return $"{key.Id:N}-{key.Uid}";
		}

		void UpdateConversationSurface (bool focus)
		{
			bool conversation = ConversationSubject.IsVisible;
			bool inPage = sharedDocument && PageVisible && currentCard != null;
			bool previewCard = currentCard != null && html != null && pictures == null;

			ConversationFooter.IsVisible = PrecedingScroll.IsVisible = conversation && !inPage && !previewCard;
			HeaderDetails.IsVisible = !inPage && !previewCard;
			UpdateAuthenticationWarning ();
			cardEntries.Clear ();

			if (!inPage || currentCard == null)
				return;

			string before = FormatCards (PrecedingCards), after = FormatCards (ConversationCards);
			string active = FormatCard (currentCard, "active", SearchCardLabel.Text, (ReaderAvatar.Content as MessageHeaders)?.Addresses, null);
			int top = 0;

			if (focus) {
				if (conversation && expansionAnchor is { } anchor && anchor.Key == ConversationRow.Key (currentCard))
					top = anchor.Top;

				expansionAnchor = null;
			}

			browser!.ExecuteScript ($"window.setConversation({ScriptJson.Quote (before)},{ScriptJson.Quote (after)},{ScriptJson.Quote (active)},{ScriptJson.Quote (currentDetails?.Markup ?? string.Empty)}," +
				$"{ScriptJson.Value (focus)},{ScriptJson.Value (!conversation || currentExpanded)},{ScriptJson.Value (conversation && IsDocumentVisible)},{ScriptJson.Value (top)});" +
				$"window.enableResponses({ScriptJson.Value (IsDocumentVisible && CardResponses.IsEnabled)});");

			foreach (var token in cardEntries.Keys) {
				if (PicturesFor (token) is { } state)
					UpdatePictureBanner (token, state);
			}
		}

		PictureState? PicturesFor (string token)
		{
			if (token == "active")
				return pictures;

			if (cardEntries.TryGetValue (token, out var entry) && expandedFrames.ContainsKey (ConversationRow.Key (entry)))
				return conversationPictures.GetValueOrDefault (ConversationRow.Key (entry));

			return null;
		}

		void UpdatePictureBanner (string token, PictureState state)
		{
			if (!IsDocumentVisible || !sharedDocument || state != PicturesFor (token))
				return;

			bool pending = state.CanDownloadImages (trusted);
			var hosts = ImageDomains.PermissionOptions (state.Content.RemoteImages.Values, trusted);
			var options = string.Join (",", hosts.Select (host => $"[{ScriptJson.Quote (host)},{ScriptJson.Value (trusted.Contains (host))}]"));

			browser!.ExecuteScript ($"window.pictureBanner({ScriptJson.Quote (token)},{ScriptJson.Value (pending)},{ScriptJson.Quote (state.Status)},[{options}]);");
		}

		void RefreshConversationPhotos ()
		{
			if (sharedDocument && PageVisible)
				browser!.ExecuteScript ("window.observeBadges();");
		}

		async void ShowCardPhoto (string token, IFolderEntry entry)
		{
			if (badge.Convert (entry, typeof (object), "address", CultureInfo.CurrentCulture) is not SenderPhotoKey key || !key.Address.Contains ('@'))
				return;

			var page = address;
			Func<bool> current = () => PageVisible && page == address && cardEntries.GetValueOrDefault (token) == entry;
			Bitmap? shown = null;
			var photo = await App.Current.ReadBadgeAsync (key, current, preview => {
				if (preview.Source != null && preview.Source != shown) {
					shown = preview.Source;
					SetCardPhoto (token, shown, preview.Status);
				}
			});

			if (photo == null || !current () || photo.Source == shown)
				return;

			if (photo.Source != null)
				SetCardPhoto (token, photo.Source, photo.Status);
			else
				browser!.ExecuteScript ($"window.showBadge({ScriptJson.Quote (token)},null);");
		}

		void SetCardPhoto (string token, Bitmap source, string status)
		{
			using var stream = new MemoryStream ();

			source.Save (stream, PngBitmapEncoderOptions.Default);
			browser!.ExecuteScript ($"window.showBadge({ScriptJson.Quote (token)},'data:image/png;base64,{Convert.ToBase64String (stream.ToArray ())}',{ScriptJson.Quote (status)});");
		}

		/// <summary>
		/// Limits the space consumed by conversation cards and headers before measuring the native document.
		/// </summary>
		/// <remarks>
		/// When conversation height is constrained, the card strips share one height allowance
		/// so cards on both sides do not crowd out the message body.
		/// </remarks>
		/// <param name="availableSize">Size offered by the reading pane, which may be unbounded.</param>
		/// <returns>The desired size of the reader with the scroll limits applied.</returns>
		protected override Size MeasureOverride (Size availableSize)
		{
			if (ConversationSubject.IsVisible && double.IsFinite (availableSize.Height)) {
				double height = Math.Max (0, availableSize.Height - 20);
				int strips = (PrecedingCards.ItemCount > 0 ? 1 : 0) + (ConversationCards.ItemCount > 0 ? 1 : 0);

				// Both card strips share one budget, including when the reading pane is below the list.
				PrecedingScroll.MaxHeight = FollowingScroll.MaxHeight = Math.Min (180, height / (4 * Math.Max (1, strips)));
				HeaderScroll.MaxHeight = Summary.IsVisible ? height / 2 : height / 4;
			} else {
				PrecedingScroll.MaxHeight = FollowingScroll.MaxHeight = 180;
				HeaderScroll.MaxHeight = Summary.IsVisible ? availableSize.Height * 0.6 : double.PositiveInfinity;
			}

			return base.MeasureOverride (availableSize);
		}

		/// <summary>
		/// Signals that the current message body is visible for the first time, not just its preview.
		/// </summary>
		internal event Action? DocumentShown;

		/// <summary>
		/// Signals when the active message is shown, hidden, folded or replaced.
		/// </summary>
		internal event Action? VisibleMessageChanged;

		/// <summary>
		/// Gets the prepared message for the active, expanded reader card only.
		/// </summary>
		/// <value>Null during loading, on previews and notices, or while the body is locked or folded.</value>
		internal MessageContent? VisibleMessage => IsDocumentVisible && currentExpanded ? pictures?.Content : null;

		/// <summary>
		/// Requests that the host open a link activated in the currently visible message.
		/// </summary>
		internal event Action<string>? LinkActivated;

		/// <summary>
		/// Notifies print controls when the reader hides, navigates, or finishes loading a document.
		/// </summary>
		internal event Action? PrintAvailabilityChanged;

		/// <summary>
		/// Gets whether the reader is displaying the document rather than loading it or showing a notice.
		/// </summary>
		/// <value>True when the current message document is shown; a header preview alone does not qualify.</value>
		internal bool IsDocumentVisible {
			get { return PageVisible && pictures != null; }
		}

		bool PageVisible {
			get { return documentVisible && address != null; }
		}

		/// <summary>
		/// Creates the reading pane and its locked-down embedded browser.
		/// </summary>
		/// <remarks>
		/// The hidden browser stays in the visual tree. The reader also restores its list of trusted image hosts.
		/// </remarks>
		public MessageReaderView ()
		{
			InitializeComponent ();

			AttachedToVisualTree += (_, _) => {
				App.Current.PhotoPermissionsChanged += RefreshConversationPhotos;
				App.Current.PaletteChanged += UpdateReaderAppearance;
			};
			DetachedFromVisualTree += (_, _) => {
				App.Current.PhotoPermissionsChanged -= RefreshConversationPhotos;
				App.Current.PaletteChanged -= UpdateReaderAppearance;
				unlocking?.Cancel ();
				authenticating?.Cancel ();
			};

			try {
				browser = CreateBrowser (BrowserHost);
			} catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or InvalidOperationException or IOException) {
				Trace.TraceWarning ("Doodle Mail reader browser failed to start: {0}", ex.Message);
				browserError = ex.Message;
			}
		}

		HtmlView CreateBrowser (Decorator host)
		{
			var view = new HtmlView ();

			view.DocumentLoaded += OnDocumentLoaded;
			view.DocumentFailed += OnDocumentFailed;
			view.MessageReceived += (_, e) => {
				if (view != browser)
					return;

				var value = e.TryGetString ();

				if (stagedAddress != null && stagedAddress == address && value?.Split (':', 2) is [var stage, var stamp] && stamp == stagedAddress) {
					if (stage == "card-ready") {
						stagedAddress = null;
						loadedAddress = address;

						ShowDocument ();
					} else if (stage == "card-failed") {
						OnDocumentFailed (view, "The native web view could not display this conversation message.");
					}

					return;
				}

				if (!PageVisible || loadedAddress != address)
					return;

				if (value?.Split (':', 3) is ["pictures", var target, var operation] && PicturesFor (target) is { } state) {
					if (operation == "once")
						_ = LoadImagesAsync (state, true);
					else if (operation.StartsWith ("host:", StringComparison.Ordinal))
						ChangePicturePermission (state, operation[5..]);
				} else if (value is "fold" or "unfold" && ConversationSubject.IsVisible && currentCard != null && currentFrame != null) {
					currentExpanded = value == "unfold";
					UpdateAuthenticationWarning ();

					if (currentExpanded)
						RememberCard ();
					else
						expandedFrames.Remove (ConversationRow.Key (currentCard));

					VisibleMessageChanged?.Invoke ();
				} else if (value?.StartsWith ("fold:", StringComparison.Ordinal) == true && cardEntries.TryGetValue (value[5..], out var folded)) {
					expandedFrames.Remove (ConversationRow.Key (folded));
				} else if (value?.Split (':', 3) is ["card", var token, var offset] && cardEntries.TryGetValue (token, out var entry) &&
					int.TryParse (offset, NumberStyles.Integer, CultureInfo.InvariantCulture, out int top)) {

					expansionAnchor = (ConversationRow.Key (entry), top);
					previousCardToken = currentCard == null ? null : CardToken (currentCard);
					CardOpened?.Invoke (entry);
				} else if (value?.StartsWith ("badge:", StringComparison.Ordinal) == true && cardEntries.TryGetValue (value[6..], out var participant)) {
					ShowCardPhoto (value[6..], participant);
				} else if (sharedDocument && value?.Split (':', 3) is [var action, var cardId, var recipientIndex] && action is "recipient" or "recipient-tip") {
					HandleRecipientAction (cardId, recipientIndex, action == "recipient-tip");
				} else if (sharedDocument && value?.Split (':', 3) is ["attachment", var attachmentOwner, var index]) {
					SaveCardAttachment (attachmentOwner, index);
				} else if (sharedDocument && value?.StartsWith ("details:", StringComparison.Ordinal) == true && DetailsFor (value[8..]) is { } details) {
					_ = ShowMessageDetailsAsync (details);
				} else if (sharedDocument && value?.StartsWith ("unlock:", StringComparison.Ordinal) == true && IsOpenActiveCard (value[7..]) && lockedHeaders != null) {
					_ = UnlockMessageAsync ();
				} else if (IsDocumentVisible && sharedDocument && CardResponses.IsEnabled && value?.Split (':', 3) is ["response", var command, var owner] && command is "reply" or "reply-all" or "forward" or "forward-attachment") {
					if (owner.Length == 0 || cardEntries.ContainsKey (owner))
						CardResponse?.Invoke (command switch {
							"reply" => ResponseKind.Reply,
							"reply-all" => ResponseKind.ReplyAll,
							"forward" => ResponseKind.Forward,
							_ => ResponseKind.ForwardAttachment
						}, cardEntries.GetValueOrDefault (owner));
				} else if (value is "link-enter" or "link-leave") {
					if (linkCursor != null)
						view.Cursor = value == "link-enter" ? linkCursor : null;

					if (value == "link-leave")
						ShowLinkTip (null);
				} else if (value?.StartsWith ("link-enter ", StringComparison.Ordinal) == true) {
					if (linkCursor != null)
						view.Cursor = linkCursor;

					ShowLinkTip (ReaderLink.Destination (value["link-enter ".Length..]));
				} else if (ReaderLink.Destination (value) is { } destination) {
					LinkActivated?.Invoke (destination);
				}
			};

			host.Child = view;

			if (OperatingSystem.IsLinux ())
				AttachOffscreenInput (view);

			return view;
		}

		void HandleRecipientAction (string cardId, string recipientIndex, bool tooltip)
		{
			if (!cardEntries.TryGetValue (cardId, out var entry) ||
				!int.TryParse (recipientIndex, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
				return;

			var fields = cardId == "active" ? (currentExpanded ? ReaderAvatar.Content as MessageHeaders : null) :
				expandedFrames.GetValueOrDefault (ConversationRow.Key (entry))?.Headers;

			if (fields?.Addresses.MailboxAt (index) is not { } mailbox)
				return;

			if (tooltip) {
				browser!.Cursor = linkCursor;
				ShowLinkTip (mailbox.Address);
			} else {
				ShowLinkTip (null);
				RecipientSelected?.Invoke (fields.AccountId, mailbox);
			}
		}

		void AttachOffscreenInput (HtmlView view)
		{
			view.AddHandler (PointerMovedEvent, (_, e) => UpdateLinkHover (e.GetPosition (view)), RoutingStrategies.Tunnel);

			view.PointerExited += (_, _) => UpdateLinkHover (new Point (-1, -1));

			view.AddHandler (PointerPressedEvent, (_, e) => {
				if (e.GetCurrentPoint (view).Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed)
					PostLinkInput ("press", e.GetPosition (view));
			}, RoutingStrategies.Tunnel);

			view.AddHandler (PointerReleasedEvent, (_, e) => {
				if (e.InitialPressMouseButton == MouseButton.Left)
					PostLinkInput ("release", e.GetPosition (view));
			}, RoutingStrategies.Tunnel);

			view.AddHandler (KeyDownEvent, (_, e) => {
				if (e.Key == Key.Enter && !enterDown) {
					enterDown = true;
					PostLinkInput ("enter", default);
				}
			}, RoutingStrategies.Tunnel);

			view.AddHandler (KeyUpEvent, (_, e) => {
				if (e.Key == Key.Enter)
					enterDown = false;
			}, RoutingStrategies.Tunnel);

			view.LostFocus += (_, _) => enterDown = false;
		}

		string LinkInputScript (string kind, Point position)
		{
			var bounds = browser!.Bounds;
			double u = bounds.Width > 0 ? position.X / bounds.Width : -1;
			double v = bounds.Height > 0 ? position.Y / bounds.Height : -1;

			return FormattableString.Invariant ($"window.doodleReaderInput?.('{kind}', {u:R}, {v:R});");
		}

		void PostLinkInput (string kind, Point position)
		{
			pendingHover = null;

			if (PageVisible)
				browser!.ExecuteScript (LinkInputScript (kind, position));
		}

		async void UpdateLinkHover (Point position)
		{
			if (!PageVisible)
				return;

			pendingHover = position;

			if (readingHover)
				return;

			readingHover = true;

			try {
				while (pendingHover is { } point && PageVisible) {
					pendingHover = null;
					await browser!.ExecuteScriptAsync (LinkInputScript ("move", point));
				}
			} finally {
				readingHover = false;
			}
		}

		void ShowLinkTip (string? destination)
		{
			if (browser == null)
				return;

			ToolTip.SetIsOpen (browser, false);
			ToolTip.SetTip (browser, destination);

			if (destination != null)
				ToolTip.SetIsOpen (browser, true);
		}

		void SetDocumentVisible (bool visible, bool retainDisplay = false)
		{
			documentVisible = visible;
			pendingHover = null;

			if (!visible && browser != null && linkCursor != null)
				browser.Cursor = null;

			if (visible)
				UpdateReaderAppearance ();
			else
				ShowLinkTip (null);

			if (!retainDisplay) {
				fullMessageOnScreen = IsDocumentVisible;
				BrowserHost.IsVisible = visible && browser == BrowserHost.Child;
				AlternateBrowserHost.IsVisible = visible && browser == AlternateBrowserHost.Child;
				UpdateConversationSurface (visible);
			}

			BrowserHost.IsEnabled = AlternateBrowserHost.IsEnabled = visible;
			VisibleMessageChanged?.Invoke ();
			PrintAvailabilityChanged?.Invoke ();
		}

		void EndRender (string stage)
		{
			rendering?.Mark (stage);
			rendering = null;
			var ended = renderEnded;
			renderEnded = null;
			ended?.Invoke ();
		}

		void Reset (string text, bool retainDisplay = false, bool keepDetails = false)
		{
			presentMessage = null;
			EndRender ("superseded");
			address = null;
			stagedAddress = null;
			loadedAddress = null;

			if (pictures != null && !conversationPictures.ContainsValue (pictures))
				pictures.Loading?.Cancel ();

			pictures = null;
			unlocking?.Cancel ();
			unlocking = null;

			if (!keepDetails) {
				authenticating?.Cancel ();
				authenticating = null;
				ClearAuthenticationWarning ();
				lockedHeaders = null;
				currentDetails = null;
				DetailsButton.IsVisible = false;

				if (!retainDisplay)
					EncryptionRow.IsVisible = SignatureRow.IsVisible = false;
			}

			UnlockButton.IsEnabled = !retainDisplay;
			html = null;
			currentFrame = null;
			plainText = false;
			SetDocumentVisible (false, retainDisplay);
			EmptyState.IsVisible = false;
			Notice.Text = text;
		}

		/// <summary>
		/// Updates only the empty pane, so a search finishing in the background cannot
		/// replace a message opened from the first results.
		/// </summary>
		internal void SetEmptyPrompt (ReaderPrompt prompt)
		{
			SearchingDoodle.IsVisible = prompt == ReaderPrompt.Searching;
			StumpedDoodle.IsVisible = !SearchingDoodle.IsVisible;
			EmptyPrompt.Text = prompt switch {
				ReaderPrompt.Searching => Localization.Shell.SearchingMail,
				ReaderPrompt.NoMatches => Localization.Shell.NoMatches,
				_ => Localization.Reader.SelectAMessageToRead
			};
		}

		/// <summary>
		/// Shows the reading pane's current search or selection prompt.
		/// </summary>
		/// <remarks>
		/// Discards the previous message and its actions before displaying the prompt.
		/// </remarks>
		internal void ShowEmpty ()
		{
			ForgetExpandedCards ();
			SetSearchContext (null);
			SetConversation (null, null, null);
			ShowNotice (string.Empty);
			EmptyState.IsVisible = true;
		}

		/// <summary>
		/// Replaces the current message with a status notice.
		/// </summary>
		/// <remarks>
		/// Clears headers, attachments, and the original source so actions cannot target the previous message.
		/// </remarks>
		/// <param name="text">Status text shown in place of the document.</param>
		internal void ShowNotice (string text)
		{
			Attachments.ItemsSource = null;
			originalSource = null;
			OriginalChanged?.Invoke ();
			Subject.Text = string.Empty;
			Headers.Inlines = null;
			Headers.Text = string.Empty;
			ReaderAvatar.IsVisible = false;
			ReaderAvatar.Content = null;
			Reset (text);
		}

		void ShowHeaders (MessageHeaders fields)
		{
			var inlines = new InlineCollection ();

			Subject.Text = fields.Subject;
			ReaderAvatar.Content = fields;
			ReaderAvatar.IsVisible = !string.IsNullOrWhiteSpace (fields.From);

			foreach (var (label, value, addresses) in fields.Details) {
				if (inlines.Count != 0)
					inlines.Add (new LineBreak ());

				inlines.Add (new Bold { Inlines = { new Run (label + ":") } });

				if (addresses != null) {
					inlines.Add (new Run (" "));

					foreach (var (text, mailbox) in HeaderAddresses.Parts (addresses)) {
						if (mailbox == null) {
							inlines.Add (new Run (text));
							continue;
						}

						var button = new Button { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } };

						button.Classes.Add ("recipient");
						ToolTip.SetTip (button, mailbox.Address);
						AutomationProperties.SetName (button, text);
						AutomationProperties.SetHelpText (button, mailbox.Address);
						button.Click += (_, _) => RecipientSelected?.Invoke (fields.AccountId, mailbox);
						inlines.Add (new InlineUIContainer { Child = button });
					}
				} else {
					inlines.Add (new Run (" " + value));
				}
			}

			Headers.Text = null;
			Headers.Inlines = inlines;
		}

		/// <summary>
		/// Invalidates actions for the previous selection without flashing a placeholder over a rendered message.
		/// </summary>
		/// <remarks>
		/// With no full message to retain, shows the summary in the same card as the eventual body.
		/// The preview has no original source and does not signal that a message has been read.
		/// </remarks>
		/// <param name="summary">Inbox summary with headers and optional preview text.</param>
		internal void BeginMessageLoad (InboxRow? summary)
		{
			bool retain = fullMessageOnScreen;

			if (retain && sharedDocument && currentCard != null && expansionAnchor?.Key == ConversationRow.Key (currentCard))
				browser!.ExecuteScript ($"window.markCardLoading({ScriptJson.Quote (CardToken (currentCard))});");

			if (!retain && summary == null) {
				ShowNotice ("Loading message...");
				return;
			}

			Attachments.IsEnabled = false;
			originalSource = null;
			Reset (string.Empty, retain);

			if (!retain && summary != null) {
				Attachments.ItemsSource = null;
				ShowHeaders (summary.Headers with { MessageKey = summary.Key });

				if (browser != null) {
					plainText = true;
					html = ReaderDocument.SummaryBody (summary.Preview, Preferences.User.Typography);
					UpdateConversationSurface (false);
					Navigate ();
				} else {
					Notice.Text = string.IsNullOrWhiteSpace (summary.Preview) ? Localization.Reader.LoadingMessage : summary.Preview;
				}
			}

			OriginalChanged?.Invoke ();
		}

		/// <summary>
		/// Gets whether a browser is available for reader zoom.
		/// </summary>
		/// <value>True if the native view was created, even if no message is currently visible.</value>
		internal bool SupportsZoom {
			get { return browser != null; }
		}

		/// <summary>
		/// Gets or sets the magnification of all message bodies without scaling headers or reader controls.
		/// </summary>
		/// <value>A positive percentage, with 100 representing the default magnification.</value>
		internal int ZoomPercent {
			get { return zoomPercent; }
			set {
				zoomPercent = value;

				UpdateReaderAppearance ();
			}
		}

		static string ReaderColor (string key)
		{
			var color = ((ISolidColorBrush) App.Current.Resource (key)!).Color;

			return $"#{color.R:X2}{color.G:X2}{color.B:X2}{color.A:X2}";
		}

		void UpdateReaderAppearance ()
		{
			if (browser == null || !PageVisible || loadedAddress != address)
				return;

			var family = FontFamily == FontFamily.Default ? FontManager.Current.DefaultFontFamily : FontFamily;
			var theme = new JsonObject {
				["ui-font"] = MailFont.CssFamily (family.Name),
				["ui-size"] = FontSize.ToString (CultureInfo.InvariantCulture) + "px",
				["surface"] = ReaderColor ("MailSurfaceBackground"),
				["ink"] = ReaderColor ("TextFillColorPrimaryBrush"),
				["header-surface"] = ReaderColor ("ControlAltFillColorTertiaryBrush"),
				["header-rule"] = ReaderColor ("ControlStrokeColorDefaultBrush"),
				["hover"] = ReaderColor ("NeutralHoverBackground"),
				["accent"] = ReaderColor ("Accent"),
				["reply-icon"] = ReaderColor ("ReplyIconBrush"),
				["forward-icon"] = ReaderColor ("ForwardIconBrush"),
				["encrypted"] = ReaderColor ("EncryptionBlueBrush"),
				["signature-passed"] = ReaderColor ("SystemFillColorSuccessBrush"),
				["signature-warning"] = ReaderColor ("SystemFillColorCautionBrush"),
				["signature-failed"] = ReaderColor ("SystemFillColorCriticalBrush")
			};

			browser.ExecuteScript ($"window.setReaderAppearance({theme.ToJsonString ()},{ScriptJson.Value (IsDark ())},{ScriptJson.Value (zoomPercent / 100d)});");
		}

		static string ReaderIconData (string key)
		{
			var resource = App.Current.Resource (key);
			using var bitmap = new RenderTargetBitmap (new PixelSize (60, 60), new Vector (288, 288));
			using var stream = new MemoryStream ();

			using (var context = bitmap.CreateDrawingContext ()) {
				if (resource is IImage image) {
					var size = image.Size * Math.Min (bitmap.Size.Width / image.Size.Width, bitmap.Size.Height / image.Size.Height);

					context.DrawImage (image, new Rect (bitmap.Size).CenterRect (new Rect (size)));
				} else {
					context.DrawGeometry (Brushes.Black, null, (Geometry) resource!);
				}
			}

			bitmap.Save (stream, PngBitmapEncoderOptions.Default);
			return ScriptJson.Quote ("data:image/png;base64," + Convert.ToBase64String (stream.ToArray ()));
		}

		async void OnDocumentLoaded (object? sender, string url)
		{
			if (sender != browser || url != address)
				return;

			bool conversation = currentCard != null;
			bool restricted;

			try {
				string input = OperatingSystem.IsLinux () ? ReaderDocument.OffscreenInteraction : string.Empty;

				if (conversation) {
					readerIcons ??= $"const readerIcons = {{reply:{ReaderIconData ("Reply")},'reply-all':{ReaderIconData ("ReplyAll")},forward:{ReaderIconData ("Forward")}," +
						$"encrypted:{ReaderIconData ("ShieldGlyph")}}};\n";
					input += readerIcons + ReaderDocument.InstallConversation + "\n";
				}

				restricted = await browser!.EvaluateAsync<bool> (input + ReaderDocument.RestrictInteraction);
			} catch (Exception ex) when (ex is not OutOfMemoryException) {
				restricted = false;
			}

			if (url != address)
				return;

			if (!restricted) {
				OnDocumentFailed (sender, "The native web view could not secure the message reader.");
				return;
			}

			loadedAddress = url;
			sharedDocument = conversation;
			ShowDocument ();
		}

		void OnDocumentFailed (object? sender, string error)
		{
			if (sender != browser || address == null)
				return;

			presentMessage?.Invoke ();
			EndRender ("render-failed");
			Reset (error, keepDetails: currentDetails != null);
		}

		/// <summary>
		/// Updates the reader when its background or inherited typeface changes.
		/// </summary>
		/// <remarks>
		/// Restyle the existing frames so selections and expanded messages survive a theme change.
		/// </remarks>
		/// <param name="change">The Avalonia property change.</param>
		protected override void OnPropertyChanged (AvaloniaPropertyChangedEventArgs change)
		{
			base.OnPropertyChanged (change);

			if (change.Property == BackgroundProperty || change.Property == FontFamilyProperty || change.Property == FontSizeProperty)
				UpdateReaderAppearance ();
		}

		bool IsDark ()
		{
			return !SystemTheme.HighContrast && Background is ISolidColorBrush { Color.R: < 128 };
		}

		/// <summary>
		/// Publishes the current document and images under a fresh address and starts loading it.
		/// </summary>
		/// <remarks>
		/// A fresh address per load means a load that completes for a superseded address is recognized as stale.
		/// </remarks>
		void Navigate ()
		{
			var current = address = $"https://doodlemail-reader.invalid/{Guid.NewGuid ():N}/";

			loadedAddress = null;

			IReadOnlyDictionary<string, ReaderImage> images = pictures != null ? pictures.Images : ReadOnlyDictionary<string, ReaderImage>.Empty;
			var document = ReaderDocument.BuildWithFrame (html!, images, plainText, IsDark (), pictures != null, out var frame, currentCard != null);

			currentFrame = currentCard != null && pictures != null ? frame : null;

			var previous = previousCardToken;

			previousCardToken = null;

			if (currentFrame != null && previous != null && sharedDocument && currentCard != null && expansionAnchor?.Key == ConversationRow.Key (currentCard) &&
				(BrowserHost.IsVisible || AlternateBrowserHost.IsVisible)) {
				stagedAddress = current;
				browser!.ExecuteScript ($"window.stageCard({ScriptJson.Quote (CardToken (currentCard))},{ScriptJson.Quote (previous)},{ScriptJson.Quote (frame)},{ScriptJson.Quote (current)});");
				return;
			}

			// A native navigation first paints an empty bootstrap page. Load it in the hidden
			// host so the previous, now inactive document remains painted until the swap.
			SetDocumentVisible (false, retainDisplay: true);

			var host = BrowserHost.IsVisible ? AlternateBrowserHost : BrowserHost;

			try {
				browser = host.Child as HtmlView ?? CreateBrowser (host);
			} catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or InvalidOperationException or IOException) {
				OnDocumentFailed (browser, $"Cannot start the message reader: {ex.Message}");
				return;
			}

			browser!.LoadHtml (current, document);
		}

		async void ShowDocument ()
		{
			bool newMessage = presentMessage != null;

			presentMessage?.Invoke ();
			presentMessage = null;

			if (currentExpanded)
				RememberCard ();

			Notice.Text = string.Empty;
			SetDocumentVisible (true);

			if (rendering != null) {
				EndRender (lockedHeaders == null ? "visible" : "locked");

				if (IsDocumentVisible)
					DocumentShown?.Invoke ();
			}

			if (newMessage && pictures != null)
				await LoadImagesAsync (pictures, false);
		}

		void OnAttachmentMenu (object? sender, RoutedEventArgs e)
		{
			using var action = ActionTiming.Begin ("MessageReaderView.AttachmentMenu");

			if (sender is not Button { DataContext: ReaderAttachment attachment } button || currentDetails?.AttachmentSource is not { } source)
				return;

			var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
			var save = new MenuItem {
				Header = Localization.Reader.SaveAs,
				Icon = new PathIcon { Width = 16, Height = 16, Data = (Geometry?) App.Current.Resource ("Save") }
			};

			save.Click += async (_, _) => await SaveAttachmentAsync (attachment, source);

			menu.Items.Add (save);
			menu.Open (button);
		}

		bool IsOpenActiveCard (string owner)
		{
			return currentExpanded && currentCard != null && CardToken (currentCard) == owner;
		}

		CardDetails? DetailsFor (string owner)
		{
			if (IsOpenActiveCard (owner))
				return currentDetails;

			return cardEntries.TryGetValue (owner, out var entry) ? expandedFrames.GetValueOrDefault (ConversationRow.Key (entry))?.Details : null;
		}

		void UpdateAuthenticationWarning ()
		{
			AuthenticationWarning.IsVisible = warningKey != null && (!ConversationSubject.IsVisible || currentExpanded);
		}

		void ClearAuthenticationWarning ()
		{
			warningKey = null;
			AuthenticationWarningText.Text = null;
			AuthenticationWarning.IsVisible = false;
		}

		void OnDismissAuthentication (object? sender, RoutedEventArgs e)
		{
			if (warningKey is { } key)
				dismissedWarnings.Add (key);

			ClearAuthenticationWarning ();
		}

		/// <summary>
		/// Checks the displayed message off the UI thread and publishes a warning only while it remains selected.
		/// </summary>
		/// <remarks>
		/// Only a newly downloaded display subtree schedules a deferred original check.
		/// Cached bodies never borrow IMAP. The verification timeout starts after download.
		/// Dismissals last for this reader and use storage identities, not Message-Id.
		/// </remarks>
		/// <param name="headers">Headers and storage identity of the active message.</param>
		/// <param name="dns">Resolver for the authentication checks, or null to use the system DNS servers.</param>
		/// <returns>Findings for this card's details dialog, or null if interrupted or unavailable.</returns>
		internal async Task<MessageAuthentication?> CheckAuthenticationAsync (MessageHeaders headers, IDnsResolver? dns = null)
		{
			if (headers.IsBodyOnly && headers.DeferredAuthentication == null)
				return null;

			if (!headers.IsBodyOnly && !headers.HasAuthenticationHeaders)
				return MessageAuthentication.Unsigned;

			using var stop = new CancellationTokenSource ();
			var token = stop.Token;

			authenticating = stop;

			try {
				Stream? original;
				MailHost? provider;

				if (headers.IsBodyOnly && headers.DeferredAuthentication is { } deferred) {
					provider = deferred.Provider;
					original = await deferred.Open (token);
				} else if (headers.AuthenticationSource is { } source) {
					provider = source.Provider;
					original = await Task.Run (source.Open, token);
				} else {
					return null;
				}

				using var stream = original;
				token.ThrowIfCancellationRequested ();

				if (stream == null)
					return MessageAuthentication.Unsigned;

				stop.CancelAfter (TimeSpan.FromSeconds (30));
				var result = await Task.Run (() => MessageAuthentication.VerifyAsync (stream, provider, dns ?? authenticationDns.Value, token), token);

				token.ThrowIfCancellationRequested ();

				if (result.Warn && headers.MessageKey is { } message && !dismissedWarnings.Contains ((headers.AccountId, message))) {
					warningKey = (headers.AccountId, message);
					AuthenticationWarningText.Text = string.Format (Localization.Reader.CouldNotVerifySender, result.Author);
					UpdateAuthenticationWarning ();
				}

				return result;
			} catch (OperationCanceledException) when (token.IsCancellationRequested) {
				return null;
			} catch (Exception ex) when (MainWindow.IsConnectionError (ex) || ex is ArgumentException) {
				Trace.TraceWarning ("Message authentication unavailable ({0}).", ex.GetType ().Name);
				return null;
			} finally {
				if (authenticating == stop)
					authenticating = null;
			}
		}

		Task ShowMessageDetailsAsync (CardDetails details)
		{
			var owner = (Window) TopLevel.GetTopLevel (this)!;
			var dialog = new MessageDetailsWindow (details.Signatures, details.Encryption, details.Locked, details.Authentication, details.BodyOnly);

			return dialog.ShowDialog (owner);
		}

		async void OnMessageDetails (object? sender, RoutedEventArgs e)
		{
			if (currentDetails != null)
				await ShowMessageDetailsAsync (currentDetails);
		}

		void SaveCardAttachment (string owner, string attachmentIndex)
		{
			if (!int.TryParse (attachmentIndex, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
				return;

			var details = DetailsFor (owner);

			if (details?.AttachmentSource is { } source && (uint) index < (uint) details.Attachments.Count)
				_ = SaveAttachmentAsync (details.Attachments[index], source);
		}

		async Task SaveAttachmentAsync (ReaderAttachment attachment, Func<string, Task<Stream>> source)
		{
			using var timing = ActionTiming.Begin ("attachment.save");
			var owner = TopLevel.GetTopLevel (this) as Window;

			try {
				var file = await TopLevel.GetTopLevel (this)!.StorageProvider.SaveFilePickerAsync (new FilePickerSaveOptions {
					Title = Localization.Reader.SaveAttachmentAs,
					SuggestedFileName = attachment.Name,
					ShowOverwritePrompt = true,
					FileTypeChoices = [new FilePickerFileType ("All files") { Patterns = ["*"] }],
				});

				if (file == null)
					return;

				string destination = file.TryGetLocalPath () ?? throw new NotSupportedException ("The selected location is not a local file.");

				await attachment.SaveAsync (source, destination);
			} catch (Exception ex) when (MainWindow.IsConnectionError (ex) || ex is ArgumentException) {
				await MessageBox.ShowAsync (owner, ex.Message, Localization.Reader.CannotSaveAttachment, MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		/// <summary>
		/// Applies saved host and wildcard permissions to reader menus and future requests, including redirects.
		/// Images already displayed and explicit one-message downloads are unaffected.
		/// </summary>
		/// <param name="hosts">Complete set of permitted ASCII hosts and patterns, matched without regard to case.</param>
		internal void SetTrustedImageHosts (string[] hosts)
		{
			trusted = hosts.ToFrozenSet (StringComparer.OrdinalIgnoreCase);

			foreach (var token in cardEntries.Keys) {
				if (PicturesFor (token) is { } state)
					UpdatePictureBanner (token, state);
			}
		}

		async void ChangePicturePermission (PictureState state, string host)
		{
			if (!ImageDomains.PermissionOptions (state.Content.RemoteImages.Values, trusted).Contains (host, StringComparer.Ordinal))
				return;

			bool allow = !trusted.Contains (host);

			try {
				var hosts = Preferences.User.ChangeTrustedImageHosts (allow ? [host] : [], allow ? [] : [host]);

				SetTrustedImageHosts (hosts);

				if (allow)
					await LoadImagesAsync (state, false);
			} catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				state.Status = "Cannot save image permission: " + ex.Message;
			}

			RefreshPictureState (state);
		}

		static string ImageFailureReason (Exception error)
		{
			return error switch {
				HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded, StatusCode: { } status } when (int) status is >= 300 and < 400 =>
					$"limit of {RemoteImageDownload.MaxRedirects} redirects reached (HTTP {(int) status})",
				HttpRequestException { StatusCode: { } status } when (int) status is >= 300 and < 400 => $"redirect not followed (HTTP {(int) status})",
				HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => "the server denied access (HTTP 403)",
				HttpRequestException { StatusCode: { } status } => $"HTTP {(int) status}",
				HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => "secure connection failed",
				HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "host name lookup failed",
				HttpRequestException { HttpRequestError: HttpRequestError.ConfigurationLimitExceeded } => "image exceeds the download limit",
				OperationCanceledException => "request timed out",
				InvalidDataException => "unsupported image format",
				IOException => "response could not be read",
				_ => "request blocked or connection failed"
			};
		}

		void RefreshPictureState (PictureState state)
		{
			foreach (var token in cardEntries.Keys) {
				if (PicturesFor (token) == state)
					UpdatePictureBanner (token, state);
			}
		}

		async Task LoadImagesAsync (PictureState state, bool once)
		{
			if (state.Loading != null) {
				state.QueuedDownload = once || state.QueuedDownload == true;
				state.Requested |= once;
				RefreshPictureState (state);
				return;
			}

			state.AwaitingAutomaticDownload = false;

			Func<string, bool>? isTrusted = once ? null : host => ImageDomains.IsTrusted (trusted, host);
			var pending = state.Content.RemoteImages.Where (image => !state.Images.ContainsKey (image.Key) && (isTrusted == null || isTrusted (image.Value.IdnHost))).ToArray ();

			if (pending.Length == 0)
				return;

			using var stop = new CancellationTokenSource ();
			var reasons = new HashSet<string> (StringComparer.Ordinal);
			const string messageLimit = "24 MiB per-message image limit reached";
			int failed = 0, loaded = 0;

			state.Loading = stop;
			state.Requested |= once;
			state.Status = string.Empty;
			RefreshPictureState (state);

			try {
				foreach (var (key, uri) in pending) {
					try {
						if (isTrusted != null && !isTrusted (uri.IdnHost))
							continue;

						if (state.Bytes >= 24 * 1024 * 1024) {
							reasons.Add (messageLimit);
							failed = pending.Length - loaded;
							break;
						}

						var image = await RemoteImageDownload.FetchAsync (uri, isTrusted, stop.Token);

						stop.Token.ThrowIfCancellationRequested ();

						if (image.Bytes.Length > 24 * 1024 * 1024 - state.Bytes) {
							reasons.Add (messageLimit);
							failed++;
							continue;
						}

						state.Images.Add (key, image);
						state.Bytes += image.Bytes.Length;
						loaded++;

						if (sharedDocument && IsDocumentVisible) {
							foreach (var token in cardEntries.Keys) {
								if (PicturesFor (token) == state)
									browser!.ExecuteScript ($"window.showPicture({ScriptJson.Quote (token)},{ScriptJson.Quote (key)},'data:{image.MimeType};base64,{Convert.ToBase64String (image.Bytes)}');");
							}
						}
					} catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException or InvalidDataException) {
						stop.Token.ThrowIfCancellationRequested ();

						reasons.Add (ImageFailureReason (ex));
						failed++;
					}
				}

				if (loaded != 0) {
					ReaderDocument.BuildWithFrame (state.Content.Html, state.Images, state.Content.IsPlainText, IsDark (), true, out var updated);

					if (pictures == state)
						currentFrame = updated;

					foreach (var pair in conversationPictures) {
						if (pair.Value == state && expandedFrames.TryGetValue (pair.Key, out var card))
							expandedFrames[pair.Key] = card with { Frame = updated };
					}
				}

				state.Status = failed == 0 ? string.Empty :
					Plural.Format (nameof (Localization.Counts.ImageErrorsOther), failed, string.Join ("; ", reasons.Order ()));
			} catch (OperationCanceledException) when (stop.IsCancellationRequested) {
			} finally {
				state.Loading = null;
				RefreshPictureState (state);
			}

			if (state.QueuedDownload is { } downloadAll && !stop.IsCancellationRequested) {
				state.QueuedDownload = null;
				await LoadImagesAsync (state, downloadAll);
			}
		}

		/// <summary>
		/// Gets the factory for opening the displayed message's original bytes.
		/// </summary>
		/// <remarks>
		/// A preview or status notice has no original stream to open. The caller disposes each stream returned by the factory.
		/// </remarks>
		/// <value>An asynchronous stream factory, or null when no original is available.</value>
		internal Func<Task<Stream>>? OriginalSource {
			get { return originalSource; }
		}

		/// <summary>
		/// Gets the mailing list commands for the message open in the reader.
		/// </summary>
		/// <value>The advertised commands, or null while loading or when none are available.</value>
		internal ListUnsubscribe? Unsubscribe {
			get { return originalSource == null ? null : (ReaderAvatar.Content as MessageHeaders)?.Unsubscribe; }
		}

		/// <summary>
		/// Reads the selected text from the displayed message.
		/// </summary>
		/// <remarks>
		/// A selection obtained after navigation to another message is discarded. The script runs from the host, which
		/// works although page scripts are disabled.
		/// </remarks>
		/// <param name="card">Expanded conversation member to query, or null for the primary message frame.</param>
		/// <returns>A task yielding the selected text, an empty string for no selection, or null if the selection could not be read or the document changed.</returns>
		internal async Task<string?> SelectedTextAsync (IFolderEntry? card = null)
		{
			if (browser == null || !CanPrint)
				return null;

			var current = address;
			string? text;

			try {
				string frame = "document.getElementById('message')";

				if (card != null) {
					var token = cardEntries.FirstOrDefault (p => ConversationRow.Key (p.Value) == ConversationRow.Key (card)).Key;

					if (token == null)
						return null;

					frame = $"document.querySelector('[data-owner=\"{token}\"]')?.closest('article').querySelector('iframe')";
				}

				text = await browser.EvaluateAsync<string> ($"return {frame}?.contentWindow.getSelection().toString() ?? '';");
			} catch (Exception ex) when (ex is not OutOfMemoryException) {
				Trace.TraceWarning ("Doodle Mail reader could not read the selection ({0}).", ex.GetType ().Name);
				return null;
			}

			return address == current ? text : null;
		}

		/// <summary>
		/// Gets whether the original message can be saved.
		/// </summary>
		/// <remarks>
		/// Saving requires a source stream factory, not a completed browser navigation.
		/// </remarks>
		/// <value>True if the reader holds an original-message source.</value>
		internal bool CanSave {
			get { return originalSource != null; }
		}

		/// <summary>
		/// Gets whether the browser is displaying the current printable document.
		/// </summary>
		/// <remarks>
		/// A hidden browser, or one whose last completed load was a previous address, is not ready to print.
		/// </remarks>
		/// <value>True when the visible browser has finished loading the current message address.</value>
		internal bool CanPrint {
			get {
				return browser != null && IsDocumentVisible && loadedAddress == address;
			}
		}

		/// <summary>
		/// Prints the displayed message.
		/// </summary>
		/// <remarks>
		/// Printing uses the rendered document rather than the original MIME stream. The frame expands for print
		/// media so the native print dialog includes more than the visible portion of a long message.
		/// </remarks>
		/// <returns>A task yielding <see langword="false"/> if the document could not be handed to the printer or viewer.</returns>
		/// <exception cref="InvalidOperationException">
		/// The current document is not ready to print.
		/// </exception>
		internal async Task<bool> PrintAsync ()
		{
			if (!CanPrint)
				throw new InvalidOperationException ("The message is not ready to print.");

			if (OperatingSystem.IsWindows () && TopLevel.GetTopLevel (this) is Window owner)
				return await ShowPrintPreviewAsync (owner, "Print message", ReaderDocument.Build (html!, pictures!.Images, plainText, IsDark ()));

			var current = address;
			bool ready;

			try {
				ready = await browser!.EvaluateAsync<bool> (ReaderDocument.PreparePrint);
			} catch (Exception ex) when (ex is not OutOfMemoryException) {
				Trace.TraceWarning ("Doodle Mail reader could not prepare the print layout ({0}).", ex.GetType ().Name);
				return false;
			}

			return ready && address == current && CanPrint && await browser.PrintAsync ();
		}

		/// <summary>
		/// Opens a separate Windows print preview for a sandboxed message or draft snapshot.
		/// </summary>
		/// <remarks>
		/// Closing the preview, including during loading, counts as cancellation rather than
		/// a print failure. The result does not indicate whether the user sent a job to a printer.
		/// </remarks>
		/// <param name="owner">The window to return to when the preview closes.</param>
		/// <param name="title">The preview window title.</param>
		/// <param name="document">An in-memory document prepared by <see cref="ReaderDocument.Build"/>.</param>
		/// <returns>A task yielding false if preview preparation or printing failed to start, otherwise true.</returns>
		internal static async Task<bool> ShowPrintPreviewAsync (Window owner, string title, string document)
		{
			// Chromium insets its print UI by 25 DIPs at the sides and bottom of the web view.
			// Extend only this disposable host; leave the window chrome and paper size alone.
			var preview = new HtmlView { Margin = new Thickness (-25, 0, -25, -25) };
			var window = new Window {
				Title = title, Icon = owner.Icon, Content = new Border { ClipToBounds = true, Child = preview }, ShowInTaskbar = false,
				Width = Math.Min (1000, owner.Bounds.Width), Height = Math.Min (780, owner.Bounds.Height),
				WindowStartupLocation = WindowStartupLocation.CenterOwner
			};
			var loaded = new TaskCompletionSource<bool> (TaskCreationOptions.RunContinuationsAsynchronously);
			var printFinished = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			bool closed = false;

			preview.DocumentLoaded += (_, _) => loaded.TrySetResult (true);
			preview.DocumentFailed += (_, reason) => loaded.TrySetException (new InvalidOperationException (reason));
			preview.MessageReceived += (_, e) => {
				if (e.TryGetString () == "afterprint")
					printFinished.TrySetResult ();
			};

			window.Closed += (_, _) => {
				closed = true;
				loaded.TrySetResult (false);
				preview.Close ();
			};

			var dismissed = window.ShowDialog (owner);

			try {
				preview.LoadHtml ("about:blank", document);

				if (!await loaded.Task || closed)
					return true; // Closing the window during loading is cancellation, not a print error.

				await preview.EvaluateAsync<bool> ("""
					window.addEventListener('afterprint', () => window.invokeCSharpAction(
						JSON.stringify({id: window.doodleMailDocument, value: 'afterprint'})), {once: true});
					return true;
					""");

				if (!await preview.EvaluateAsync<bool> (ReaderDocument.RestrictInteraction) ||
					!await preview.EvaluateAsync<bool> (ReaderDocument.PreparePrint) || !await preview.PrintAsync ())
					return false;

				await Task.WhenAny (dismissed, printFinished.Task);
				return true;
			} catch (Exception ex) when (ex is not OutOfMemoryException) {
				if (closed)
					return true;

				Trace.TraceWarning ("Doodle Mail could not open the print preview ({0}).", ex.GetType ().Name);
				return false;
			} finally {
				if (!closed)
					window.Close ();
			}
		}

		/// <summary>
		/// Prompts for a destination and writes the original message as an EML file.
		/// </summary>
		/// <remarks>
		/// Canceling leaves the destination untouched. The copy is completed in a sibling file before replacing the destination.
		/// </remarks>
		/// <param name="owner">Window that owns the save dialog.</param>
		/// <returns>A task that completes after cancellation or after the original has been saved.</returns>
		/// <exception cref="InvalidOperationException">
		/// No original message source is available.
		/// </exception>
		/// <exception cref="IOException">
		/// The message could not be copied or the destination file could not be replaced.
		/// </exception>
		/// <exception cref="UnauthorizedAccessException">
		/// Access to the original message, destination file or destination directory was denied.
		/// </exception>
		/// <exception cref="NotSupportedException">
		/// The chosen location is not a local file.
		/// </exception>
		internal async Task SaveMessageAsync (Window owner)
		{
			var source = originalSource ?? throw new InvalidOperationException ("The message is not ready to save.");
			var file = await owner.StorageProvider.SaveFilePickerAsync (new FilePickerSaveOptions {
				Title = Localization.Reader.SaveMessageAs,
				SuggestedFileName = ReaderAttachment.MessageFileName (Subject.Text ?? string.Empty),
				DefaultExtension = "eml",
				ShowOverwritePrompt = true,
				FileTypeChoices = [new FilePickerFileType ("Email messages") { Patterns = ["*.eml"], MimeTypes = ["message/rfc822"] }],
			});

			if (file == null)
				return;

			string destination = file.TryGetLocalPath () ?? throw new NotSupportedException ("The selected location is not a local file.");
			using var input = await source ();
			string temp = Path.Combine (Path.GetDirectoryName (destination)!, Path.GetRandomFileName ());
			using var output = new FileStream (temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);

			try {
				await input.CopyToAsync (output);
				output.Close ();
				File.Move (temp, destination, true);
			} finally {
				output.Close ();
				File.Delete (temp);
			}
		}

		/// <summary>
		/// Shows the message headers, attachments, and rendered document.
		/// </summary>
		/// <remarks>
		/// Each render uses a distinct local address so a superseded navigation cannot display the previous message.
		/// </remarks>
		/// <param name="content">Prepared headers, HTML, images, and attachment metadata.</param>
		/// <param name="openSource">Factory that opens the original for an empty path, or a specific IMAP attachment section.</param>
		/// <param name="timing">Timing context for navigation and rendering.</param>
		/// <param name="onRenderEnded">Called when this message is displayed, fails, or is superseded.</param>
		internal void ShowMessage (MessageContent content, Func<string, Task<Stream>> openSource, ActionTiming timing, Action onRenderEnded)
		{
			Display (content, () => openSource (string.Empty), timing, openSource, false, onRenderEnded);
		}

		async void OnUnlockMessage (object? sender, RoutedEventArgs e)
		{
			await UnlockMessageAsync ();
		}

		async Task UnlockMessageAsync ()
		{
			if (originalSource is not { } source || lockedHeaders is not { } headers || unlocking != null || TopLevel.GetTopLevel (this) is not Window owner)
				return;

			using var stop = new CancellationTokenSource ();
			var token = stop.Token;
			char[]? passphrase = null;

			unlocking = stop;
			UnlockButton.IsEnabled = false;

			if (sharedDocument && PageVisible)
				browser!.ExecuteScript ("document.querySelector('[data-unlock]')?.setAttribute('disabled','');");

			try {
				using var stream = await source ();
				using var message = await Task.Run (() => MimeMessage.Load (stream, MimeContentStorage.Source, token), token);
				var keys = IncomingAutocrypt.Keys;
				var key = await Task.Run (() => OfflineOpenPgpContext.FindRecipient (message, keys, token), token);

				token.ThrowIfCancellationRequested ();

				var prompt = new UnlockSigningKeyWindow (key.Mailbox ?? key.UserId, key.Fingerprint, decrypt: true);

				passphrase = await prompt.ShowDialog<char[]?> (owner);

				if (passphrase == null)
					return;

				var result = await Task.Run (() => {
					var ring = keys.ReadPersonalKeyRing (key.Fingerprint, OpenPgpProfile.UnprotectSecret);
					using var context = message.Body is MultipartEncrypted
						? new OfflineOpenPgpContext (personal: ring, password: _ => new string (passphrase))
						: OfflineOpenPgpContext.ForReading (message, keys, token, ring, _ => new string (passphrase));

					return MessageContent.Unlock (message, context, keys, token);
				}, token);

				token.ThrowIfCancellationRequested ();

				Func<string, Task<Stream>>? files = result.Content.InlineEncryption ? _ => source () :
					result.AttachmentMessage is { } bytes ? _ => Task.FromResult<Stream> (new MemoryStream (bytes, false)) : null;

				Display (result.Content with { Headers = headers }, source, ActionTiming.Start ("message.unlock"), files, true);
			} catch (OperationCanceledException) when (token.IsCancellationRequested) {
			} catch (Exception ex) when (OpenPgpProfile.IsKeyError (ex) || ex is PrivateKeyNotFoundException) {
				if (!token.IsCancellationRequested) {
					var error = ex is UnauthorizedAccessException ? "Could not unlock the personal key. Check its passphrase." : "Cannot unlock message: " + ex.Message;

					if (sharedDocument && PageVisible)
						await MessageBox.ShowAsync (owner, error, Localization.Reader.CannotUnlockMessage, MessageBoxButton.OK, MessageBoxImage.Error);
					else
						Notice.Text = error;
				}
			} finally {
				if (passphrase != null)
					Array.Clear (passphrase);

				if (unlocking == stop) {
					unlocking = null;
					UnlockButton.IsEnabled = true;

					if (sharedDocument && PageVisible)
						browser!.ExecuteScript ("document.querySelector('[data-unlock]')?.removeAttribute('disabled');");
				}
			}
		}

		void Display (MessageContent content, Func<Task<Stream>> openSource, ActionTiming timing, Func<string, Task<Stream>>? files, bool unlocked, Action? onRenderEnded = null)
		{
			Reset (Notice.Text ?? string.Empty, retainDisplay: !content.IsLocked && browser != null);

			rendering = timing;
			renderEnded = onRenderEnded;

			presentMessage = () => {
				var signature = ReaderSignature.Banner (content.Signatures);
				string? encryption = unlocked ? "Encrypted to you with OpenPGP" : content.IsLocked ? "Encrypted with OpenPGP" : null;

				if (content.InlineEncryption)
					encryption = unlocked ? "Inline OpenPGP text decrypted. Attachments are outside the encrypted block." : "Encrypted inline OpenPGP text";

				ShowHeaders (content.Headers);
				originalSource = openSource;

				var markup = currentCard == null ? string.Empty : ReaderDocument.MessageDetails (CardToken (currentCard), content.Attachments, signature, encryption, content.IsLocked);
				var authentication = CheckAuthenticationAsync (content.Headers);

				currentDetails = new CardDetails (markup, content.Signatures, encryption, content.IsLocked, content.Headers.IsBodyOnly, content.Attachments, files, authentication);

				DetailsButton.IsVisible = true;
				lockedHeaders = content.IsLocked ? content.Headers : null;
				Attachments.ItemsSource = content.Attachments;
				Attachments.IsEnabled = UnlockButton.IsEnabled = true;
				EncryptionRow.IsVisible = encryption != null;
				SignatureRow.IsVisible = signature != null;
				SignatureStatus.Text = signature?.Text;

				if (signature != null) {
					SignatureIcon.Data = Geometry.Parse (signature.IconPath);
					SignatureIcon.Classes.Replace (["signature-finding", signature.Mark.ToString ()]);
				}

				EncryptionStatus.Text = encryption;
				UnlockButton.IsVisible = content.IsLocked;
				OriginalChanged?.Invoke ();
			};

			if (content.IsLocked) {
				const string notice = "Unlock this message to read its body and attachments.";

				if (currentCard != null && browser != null) {
					expandedFrames.Remove (ConversationRow.Key (currentCard));
					html = ReaderDocument.Body (notice, true);
					plainText = true;
					Navigate ();
				} else {
					presentMessage ();
					presentMessage = null;
					Notice.Text = notice;
					EndRender ("locked");
				}
				return;
			}

			if (browser == null) {
				presentMessage ();
				EndRender ("render-failed");
				Reset ($"Cannot start the message reader: {browserError}", keepDetails: true);
				return;
			}

			pictures = new PictureState (content);

			if (ConversationSubject.IsVisible && currentCard != null && content.RemoteImages.Count > 0) {
				var key = ConversationRow.Key (currentCard);

				if (conversationPictures.TryGetValue (key, out var saved) && !unlocked)
					pictures = saved;
				else
					conversationPictures[key] = pictures;
			}

			html = pictures.Content.Html;
			plainText = content.IsPlainText;

			timing.Mark ("navigate");
			Navigate ();
		}
	}
}
