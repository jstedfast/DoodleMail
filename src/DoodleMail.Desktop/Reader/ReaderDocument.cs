// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using System.Text;
using AngleSharp.Html.Parser;
using MimeKit;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Builds the reader's outer document and its scriptless, sandboxed message frames.
	/// </summary>
	/// <remarks>
	/// Message bodies are prepared separately from the trusted conversation controls. Only the
	/// outer document hosts actions such as unlocking a message or saving an attachment.
	/// </remarks>
	internal static class ReaderDocument
	{
		const string Policy = "default-src 'none'; script-src 'none'; img-src data:; style-src 'unsafe-inline'; frame-src 'none'; base-uri 'none'; form-action 'none'";

		/// <summary>
		/// Wraps prepared message markup in the body styles shared by summary previews and full messages.
		/// </summary>
		/// <remarks>
		/// Both markup arguments are inserted verbatim. Sanitize authored HTML and encode header
		/// values before calling this method.
		/// </remarks>
		/// <param name="markup">Prepared markup for the message body or preview.</param>
		/// <param name="plainText">True to include the reader's dark screen colors for converted plain text.</param>
		/// <param name="printHeaders">Header markup hidden on screen, or null to omit the print header.</param>
		/// <returns>Styled HTML ready for the reader's frame builder.</returns>
		internal static string Body (string markup, bool plainText, string? printHeaders = null)
		{
			// Chromium has no per-browser preferred color scheme, so dark plain text uses a root class.
			var screenColors = plainText ? "@media screen and (forced-colors:none){" +
				":root.doodlemail-dark{color-scheme:dark;background:#292929;color:#fff}.doodlemail-dark a:any-link{color:#db97ff}}" : "";

			return "<!doctype html><meta charset=utf-8><style>body{font:1rem 'Segoe UI',sans-serif;overflow-wrap:anywhere}pre{white-space:pre-wrap}" +
				"blockquote{margin:.25em 0;padding-inline-start:.65em;border-inline-start:3px solid #637b96}" +
				screenColors + "@media screen{#doodlemail-print-headers{display:none}}</style>" +
				(printHeaders == null ? "" : "<header id=\"doodlemail-print-headers\">" + printHeaders + "</header>") + markup;
		}

		/// <summary>
		/// Displays an envelope snippet as plain text in the reading font, never as message HTML or active links.
		/// </summary>
		/// <param name="preview">The summary text, or null or whitespace to show a loading message.</param>
		/// <param name="typography">Reading preferences for plain text.</param>
		/// <returns>A styled preview document marked as busy while the full message loads.</returns>
		internal static string SummaryBody (string? preview, MailTypography typography)
		{
			var text = string.IsNullOrWhiteSpace (preview) ? "Loading message..." : preview;

			return Body ("<style>.mail-body{white-space:pre-wrap;" + typography.ReaderCss (false) + "}</style>" +
				"<article class=\"mail-body\" aria-label=\"Message preview\" aria-busy=\"true\">" + WebUtility.HtmlEncode (text) + "</article>", true);
		}

		/// <summary>
		/// Formats a summary button for the trusted outer document. Only its generated token routes an action.
		/// </summary>
		/// <remarks>
		/// Display strings are HTML-encoded. Supply only reader-generated markup for the frame
		/// and details, which are inserted directly into an expanded card.
		/// </remarks>
		/// <param name="token">Opaque identifier assigned to this card by the reader.</param>
		/// <param name="sender">Sender label, also used when the From list is empty.</param>
		/// <param name="initials">Text shown inside the sender badge.</param>
		/// <param name="color">CSS background color chosen for the badge.</param>
		/// <param name="date">Formatted message date.</param>
		/// <param name="preview">Summary snippet, or null if unavailable.</param>
		/// <param name="addresses">Header addresses for an expanded card, or null for a collapsed summary.</param>
		/// <param name="frame">Isolated body frame markup, or null to produce only the header controls.</param>
		/// <param name="details">Security and attachment controls to place above the frame, if any.</param>
		/// <param name="detailsOwner">Message token for a header without its own frame, or null to omit its details button.</param>
		/// <param name="label">Search match or context label with the source folder, or null for an ordinary card.</param>
		/// <returns>Header controls alone or a complete conversation article containing the frame.</returns>
		internal static string Card (string token, string sender, string initials, string color, string date, string? preview, HeaderAddresses? addresses, string? frame, string? details = null, string? detailsOwner = null, string? label = null)
		{
			var id = WebUtility.HtmlEncode (token);
			string status = label == null ? "" : $"<span class=\"search-label\" title=\"{WebUtility.HtmlEncode (label)}\">{WebUtility.HtmlEncode (label)}</span>";
			string fold = addresses == null ? "aria-expanded=\"false\"" : $"aria-expanded=\"true\" data-fold=\"{id}\"";
			string button = $"<button class=\"card\" data-card=\"{id}\" {fold}><span class=\"avatar\"><span style=\"background:{WebUtility.HtmlEncode (color)}\">" +
				$"{WebUtility.HtmlEncode (initials)}</span></span><strong>{WebUtility.HtmlEncode (sender)}</strong><span class=\"stamp\">{status}<time>{WebUtility.HtmlEncode (date)}</time></span>" +
				$"<span class=\"snippet\" data-preview=\"{WebUtility.HtmlEncode (preview)}\">{WebUtility.HtmlEncode (preview)}</span></button>";

			if (addresses != null)
				button += AddressButtons (addresses, sender, frame != null ? token : detailsOwner);

			return frame == null ? button : $"<article><header>{button}<div class=\"actions\" data-owner=\"{id}\"></div></header>{ReaderControls (details)}{frame}</article>";
		}

		// All reader banners, including ones added after load, belong above the sender-content boundary.
		static string ReaderControls (string? details) => $"<section class=\"reader-controls conversation-ui\" aria-label=\"Doodle Mail message controls\">{details}</section>";

		/// <summary>
		/// Formats security notices and attachment menus for the trusted shell, outside the message body.
		/// </summary>
		/// <remarks>
		/// Attachment commands carry only an index into the owning message's list, never a filename or MIME path.
		/// </remarks>
		/// <param name="owner">Reader token identifying the message whose controls are being built.</param>
		/// <param name="attachments">Saveable parts in the order used to resolve attachment commands.</param>
		/// <param name="signature">Signature finding to display, or null to omit the signature notice.</param>
		/// <param name="encryption">Encryption status text, or null to omit the encryption notice.</param>
		/// <param name="locked">True to include an unlock button in the encryption notice.</param>
		/// <returns>Markup for the supplied notices and attachments, or an empty string if there are none.</returns>
		internal static string MessageDetails (string owner, IReadOnlyList<ReaderAttachment> attachments, SignatureFinding? signature, string? encryption, bool locked)
		{
			if (attachments.Count == 0 && signature == null && encryption == null)
				return "";

			var html = new StringBuilder ("<div class=\"message-details\" data-message=\"");
			html.Append (WebUtility.HtmlEncode (owner)).Append ("\">");

			if (encryption != null) {
				html.Append ("<div class=\"security-notice encrypted\"><span>").Append (WebUtility.HtmlEncode (encryption)).Append ("</span>");

				if (locked)
					html.Append (" <button type=\"button\" data-unlock>Unlock message</button>");

				html.Append ("</div>");
			}

			if (signature != null) {
				html.Append ("<div class=\"security-notice signed ").Append (signature.Mark).Append ("\">")
					.Append ("<svg aria-hidden=\"true\" viewBox=\"0 0 20 20\" width=\"20\" height=\"20\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.7\" stroke-linecap=\"round\" stroke-linejoin=\"round\"><path d=\"")
					.Append (signature.IconPath).Append ("\"/></svg><span>").Append (WebUtility.HtmlEncode (signature.Text)).Append ("</span></div>");
			}

			if (attachments.Count > 0) {
				html.Append ("<div class=\"attachments\" role=\"group\" aria-label=\"Attachments\">");

				for (int i = 0; i < attachments.Count; i++) {
					var name = WebUtility.HtmlEncode (attachments[i].Name);

					html.Append ("<span class=\"attachment\"><button type=\"button\" aria-haspopup=\"dialog\" title=\"").Append (name)
						.Append ("\"><svg aria-hidden=\"true\" viewBox=\"0 0 16 16\" width=\"14\" height=\"16\" fill=\"none\" stroke=\"currentColor\" stroke-linecap=\"round\">" +
							"<path d=\"M11,4 V11 A3,3 0 0 1 5,11 V3.5 A2,2 0 0 1 9,3.5 V10.5 A1,1 0 0 1 7,10.5 V5\"/></svg><span>")
						.Append (name).Append ("</span><small>").Append (WebUtility.HtmlEncode (attachments[i].MimeType))
						.Append ("</small><i class=\"chevron\"></i></button><span popover=\"auto\" role=\"dialog\" aria-label=\"Attachment actions\"><button type=\"button\" data-save-attachment=\"")
						.Append (i).Append ("\">Save as...</button></span></span>");
				}

				html.Append ("</div>");
			}

			return html.Append ("</div>").ToString ();
		}

		static string AddressButtons (HeaderAddresses addresses, string sender, string? detailsOwner)
		{
			var html = new StringBuilder ();
			int index = 0;

			if (addresses.From.Count > 0 || detailsOwner != null) {
				html.Append ("<strong class=\"senders header-addresses\">");

				if (addresses.From.Count > 0)
					AppendMailboxes (html, addresses.From, ref index);
				else
					html.Append (WebUtility.HtmlEncode (sender));

				if (detailsOwner != null) {
					html.Append ("<button type=\"button\" class=\"info-button\" aria-label=\"Message details\" title=\"Message details\" data-details=\"")
						.Append (WebUtility.HtmlEncode (detailsOwner)).Append ("\"><svg aria-hidden=\"true\" viewBox=\"0 0 20 20\" width=\"16\" height=\"16\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.5\">" +
							"<circle cx=\"10\" cy=\"10\" r=\"8\"/><path d=\"M10 9v5\"/><circle cx=\"10\" cy=\"6\" r=\"1\" fill=\"currentColor\" stroke=\"none\"/></svg></button>");
				}

				html.Append ("</strong>");
			}

			html.Append ("<div class=\"recipients header-addresses\">");

			foreach (var (label, list) in new[] { ("To", addresses.To), ("Cc", addresses.Cc) }) {
				if (list.Count == 0)
					continue;

				html.Append ("<div>").Append (label).Append (": ");

				AppendMailboxes (html, list, ref index);
				html.Append ("</div>");
			}

			return html.Append ("</div>").ToString ();
		}

		static void AppendMailboxes (StringBuilder html, InternetAddressList list, ref int index)
		{
			foreach (var (text, mailbox) in HeaderAddresses.Parts (list)) {
				if (mailbox == null) {
					html.Append (WebUtility.HtmlEncode (text));
					continue;
				}

				var address = WebUtility.HtmlEncode (mailbox.Address);

				html.Append ($"<button type=\"button\" data-recipient=\"{index++}\" aria-description=\"{address}\"");

				if (!OperatingSystem.IsLinux ())
					html.Append ($" title=\"{address}\"");

				html.Append ('>').Append (WebUtility.HtmlEncode (text)).Append ("</button>");
			}
		}

		/// <summary>
		/// Places summary cards around the existing isolated frame and lets the outer document own vertical scrolling.
		/// </summary>
		internal const string InstallConversation = """
			let frame = document.getElementById('message');
			const doc = frame.contentDocument;
			if (!doc?.body || doc.URL !== 'about:srcdoc') return false;
			const style = document.createElement('style');
			style.textContent = `
				@media screen {
					html,body {height:auto}
					:root {font:var(--ui-size) var(--ui-font);color:var(--ink);background:var(--surface);accent-color:var(--accent);overflow-anchor:none}
					button:focus-visible {outline:2px solid var(--accent);outline-offset:-2px}
					iframe {height:var(--body-height,1px)}
					.card,article header:has(.card[aria-expanded=true]) {display:grid;grid-template-columns:auto minmax(0,1fr) auto;
						grid-template-rows:minmax(max(22px,calc(1lh + 4px)),auto) auto;gap:2px 8px;padding:4px 8px}
					.card {box-sizing:border-box;width:100%;margin:4px 0;align-items:center;text-align:start;
						color:inherit;background:var(--surface);border:1px solid var(--header-rule);border-radius:5px;font:inherit;cursor:pointer}
					.card[aria-expanded=false]:hover {background:var(--hover)}
					.avatar {grid-area:1/1/3/2;align-self:start;width:36px;height:36px;border-radius:50%;overflow:hidden}
					.avatar span {display:grid;place-items:center;height:100%;color:white}
					.avatar:has(img) span {display:none}
					.avatar img {display:block;width:100%;height:100%;object-fit:cover}
					.card strong,.snippet {overflow:hidden;white-space:nowrap;text-overflow:ellipsis}
					.card strong,.senders {font-weight:600}
					.card strong {grid-area:1/2}
					.card[aria-expanded=false] strong {grid-column:2/4}
					.card .stamp {grid-area:2/3;place-self:start end;text-align:end}
					.search-label {display:block;max-width:38vw;overflow:hidden;white-space:nowrap;text-overflow:ellipsis;font-weight:600}
					.snippet {grid-area:2/2;align-self:start;opacity:.75}
					.card[aria-expanded=true] .snippet,.card[aria-expanded=false] ~ .header-addresses {display:none}
					.card[aria-expanded=true]:has(+ .senders) strong {opacity:0}
					.senders {grid-area:1/2;align-self:center}
					.recipients {grid-area:2/2;align-self:start}
					.header-addresses {z-index:1;min-width:0;pointer-events:none;overflow-wrap:anywhere}
					.header-addresses button {pointer-events:auto;font:inherit;color:inherit;background:transparent;
						border:0;padding:0;cursor:pointer;max-width:100%;text-align:start;overflow-wrap:anywhere}
					.header-addresses button:is(:hover,:focus-visible) {text-decoration:underline;text-underline-offset:.15em}
					.header-addresses .info-button {display:inline-grid;place-items:center;vertical-align:middle;width:22px;height:22px;margin-inline-start:4px;border-radius:50%}
					.info-button:is(:hover,:focus-visible) {background:var(--hover)}
					article:has(iframe) {margin:4px 0;border:1px solid var(--header-rule);border-radius:5px}
					article:has(iframe:not([hidden])) {padding-bottom:8px}
					article:has(iframe) .card {border:0;margin:0;border-radius:4px}
					article header:has(.card[aria-expanded=true]),.reader-controls {background:var(--header-surface)}
					article header:has(.card[aria-expanded=true]) {border-radius:4px 4px 0 0}
					article > .message-body:has(iframe:not([hidden])) {border-top:1px solid var(--header-rule)}
					@media (forced-colors:active) {article > .message-body {border-color:CanvasText}}
					article header .card[aria-expanded=true] {grid-area:1/1/3/4;grid-template:subgrid/subgrid;padding:0;background:transparent}
					.card:disabled {color:inherit;opacity:1;cursor:default}
					.picture-banner:not([hidden]) {display:flex;align-items:center;flex-wrap:wrap;gap:4px 12px;
						padding:4px 6px;background:color-mix(in srgb,var(--signature-warning) 10%,var(--surface));
						border-block:1px solid color-mix(in srgb,var(--signature-warning) 45%,var(--surface));overflow-wrap:anywhere}
					@media (forced-colors:active) {
						.picture-banner:not([hidden]) {background:Canvas;border-block-color:CanvasText}
					}
					.picture-split {display:inline-flex;margin-inline-start:auto;border:1px solid var(--header-rule);border-radius:4px;background:var(--surface)}
					.picture-split button {border:0;background:transparent;color:inherit;font:inherit;padding:4px 8px;cursor:pointer}
					.picture-split button:is(:hover,:focus-visible) {background:var(--hover)}
					.picture-split > button + button {border-inline-start:1px solid var(--header-rule)}
					.picture-split .chevron {display:inline-block}
					.reader-controls:not(:has(> :not([hidden]))),article:has(.card[aria-expanded=false]) > .reader-controls {display:none}
					.message-details {padding:0 6px 6px;overflow-wrap:anywhere}
					.security-notice {display:flex;padding:4px 8px;font-weight:600;white-space:pre-line;border-radius:3px;
						border:1px solid var(--notice-color);border-inline-start-width:3px;background:color-mix(in srgb,var(--notice-color) 8%,transparent)}
					.security-notice + .security-notice {margin-block-start:6px}
					.security-notice.encrypted {--notice-color:var(--encrypted);align-items:center;flex-wrap:wrap;gap:4px 12px}
					.security-notice [data-unlock] {margin-inline-start:auto}
					.security-notice.signed {align-items:start;gap:6px}
					.signed.Passed {--notice-color:var(--signature-passed)}
					.signed.Warning {--notice-color:var(--signature-warning)}
					.signed.Failed {--notice-color:var(--signature-failed)}
					.security-notice.signed svg {flex:none;color:var(--notice-color)}
					.security-notice.encrypted > span::before {content:'';display:inline-block;width:16px;height:16px;vertical-align:text-bottom;
						margin-inline-end:6px;background:var(--notice-color);mask:url(${readerIcons.encrypted}) center/contain no-repeat}
					@media (forced-colors:active) {
						.security-notice:is(.signed,.encrypted) {--notice-color:CanvasText;background:Canvas}
						.security-notice.encrypted > span::before {forced-color-adjust:none}
					}
					.message-details button {font:inherit;color:inherit;background:var(--surface);border:1px solid var(--header-rule);border-radius:4px;padding:4px 8px;cursor:pointer}
					.message-details button:is(:hover,:focus-visible) {background:var(--hover)}
					.attachments {display:flex;flex-wrap:wrap;gap:6px;max-height:8em;overflow:auto;padding:2px}
					.attachment {max-width:100%}
					.attachment > button {display:grid;grid-template-columns:auto minmax(0,1fr) auto;column-gap:8px;align-items:center;text-align:start;max-width:min(100%,18em)}
					.attachment > button :is(span,small) {grid-column:2;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
					.attachment svg,.attachment .chevron {grid-row:1/3}
					.attachment svg {grid-column:1}
					.attachment .chevron {grid-column:3}
					.actions {grid-area:1/3;z-index:1;display:flex;align-items:center;justify-content:flex-end;gap:2px}
					.actions button {display:inline-flex;align-items:center;gap:4px;font:inherit;color:inherit;background:transparent;
						border:0;border-radius:4px;padding:2px 5px;cursor:pointer}
					.actions button:hover,.actions button:focus-visible {background:var(--hover)}
					.actions button:disabled {opacity:.5;cursor:default}
					.actions i {width:18px;height:18px;color:var(--reply-icon);background:currentColor;mask:var(--glyph) center/contain no-repeat}
					.actions .forward-icon {color:var(--forward-icon)}
					@media (forced-colors:active) {
						.actions button i {forced-color-adjust:none;background:ButtonText}
						.actions button:disabled i {background:GrayText}
					}
					.chevron {width:6px;height:6px;border:solid currentColor;border-width:0 1.5px 1.5px 0;transform:translateY(-2px) rotate(45deg)}
					:is(.actions,.picture-split,.attachment) [popover] {position:fixed;inset:auto;margin:0;padding:4px;color:var(--ink);background:var(--surface);
						border:1px solid var(--header-rule);border-radius:5px}
					:is(.actions,.picture-split) [popover] button {display:block;text-align:start;width:100%}
					.picture-split [popover] {max-width:calc(100vw - 16px);overflow-wrap:anywhere;overflow:auto}
					@media(max-width:600px) {.actions button span {display:none}}
					iframe[hidden],#responses[hidden] {display:none}
				}
				@media print {.conversation-ui {display:none!important}}`;
			document.head.append(style);
			const controlsFor = target => target.closest('article').querySelector('.reader-controls');
			const section = id => {
				const el = document.createElement(id === 'active-header' ? 'header' : 'section');
				el.className = 'conversation-ui'; el.id = id;
				controlsFor(frame).before(el);
				return el;
			};
			let header = section('active-header'), responses = section('responses');
			responses.classList.add('actions');
			let staged;
			window.stageCard = (token,previous,markup,id) => {
				staged?.article.remove();
				const button = document.querySelector(`.card[data-card="${token}"]`);
				if (!button) throw Error('The conversation card is no longer available.');
				const article = document.createElement('article');
				article.style.cssText = 'position:fixed;left:0;top:0;visibility:hidden;pointer-events:none;box-sizing:border-box;width:100%';
				article.innerHTML = markup;
				article.prepend(controlsFor(frame).cloneNode(false));
				const body = article.querySelector('iframe');
				staged = {article,button,previous,body};
				const report = kind => window.invokeCSharpAction(JSON.stringify({id:window.doodleMailDocument,value:kind+':'+id}));
				const timeout = setTimeout(() => { if (staged?.body === body) report('card-failed'); },30000);
				body.addEventListener('load',() => {
					if (staged?.body !== body || body.contentDocument?.URL !== 'about:srcdoc') return;
					clearTimeout(timeout);
					try {
						window.secureReaderFrame(body.contentDocument);
						fit(body);
						body.dataset.observed = 'true';
						report('card-ready');
					} catch { report('card-failed'); }
				},{once:true});
				(button.closest('article') ?? button).after(article);
			};
			const pictureFrame = token => token === 'active' ? frame :
				document.querySelector(`.actions[data-owner="${token}"]`)?.closest('article').querySelector('iframe');
			window.showPicture = (token,key,src) => {
				const target = pictureFrame(token);
				if (!target) return;
				const apply = () => {
					for (const image of target.contentDocument.querySelectorAll('img[data-picture-key]'))
						if (image.dataset.pictureKey === key) image.src = src;
				};
				if (target.contentDocument?.URL === 'about:srcdoc') apply();
				else target.addEventListener('load',apply,{once:true});
			};
			window.pictureBanner = (token,pending,status,hosts) => {
				const target = pictureFrame(token);
				if (!target) return;
				const controls = controlsFor(target);
				controls.querySelector('.picture-banner')?.remove();
				if (!pending && !status) return;
				const banner = document.createElement('div');
				banner.className = 'picture-banner';
				banner.append(document.createTextNode(status || 'Remote images were blocked to protect your privacy.'));
				if (pending) {
					const split = document.createElement('span'), download = document.createElement('button');
					split.className = 'picture-split';
					download.textContent = 'Download images'; download.dataset.pictures = token;
					download.title = 'Download for this message only. Image hosts may learn that you opened it.';
					const arrow = document.createElement('button'), icon = document.createElement('i'), menu = document.createElement('div');
					icon.className = 'chevron'; arrow.append(icon);
					arrow.title = 'Image permissions by site'; arrow.setAttribute('aria-label',arrow.title);
					menu.id = 'picture-permissions-' + token; menu.popover = 'auto'; arrow.popoverTargetElement = menu;
					for (const [host,allowed] of hosts) {
						const option = document.createElement('button');
						option.textContent = (allowed ? 'Stop allowing ' : 'Always allow ') + host;
						option.dataset.pictures = token; option.dataset.host = host; menu.append(option);
					}
					split.append(download,arrow,menu); banner.append(split);
				}
				controls.append(banner);
			};
			const badges = new IntersectionObserver(entries => {
				for (const {target,isIntersecting} of entries) if (isIntersecting) {
					badges.unobserve(target);
					window.invokeCSharpAction(JSON.stringify({id:window.doodleMailDocument,value:'badge:' + target.dataset.card}));
				}
			});
			window.observeBadges = (reset = true) => {
				badges.disconnect();
				for (const b of document.querySelectorAll('button.card')) {
					if (reset) b.querySelector('.avatar img')?.remove();
					if (!b.querySelector('.avatar img')) badges.observe(b);
				}
			};
			window.showBadge = (token,src,title) => {
				const avatar = document.querySelector(`button[data-card="${token}"] .avatar`);
				if (!avatar || avatar.querySelector('img')) return;
				const img = document.createElement('img'); img.src = src; img.title = title; img.alt = '';
				img.onerror = () => img.remove();
				avatar.append(img);
			};
			let toggle;
			window.markCardLoading = token => {
				const button = document.querySelector(`.card[data-card="${token}"]`);
				if (!button) return;
				button.setAttribute('aria-busy','true');
				button.querySelector('.snippet').textContent = 'Loading message...';
			};
			const awaitingReveal = new Set();
			const keepAt = (element,top) => window.scrollBy(0,element.getBoundingClientRect().top - top);
			for (const type of ['pointerdown','wheel','keydown','touchstart'])
				window.addEventListener(type,() => awaitingReveal.clear(),{capture:true,passive:true});
			document.addEventListener('click', event => {
				const button = event.target.closest('button');
				if (!event.isTrusted || !button) return;
				let value;
				if (button.popoverTargetElement) {
					const menu = button.popoverTargetElement;
					const rect = button.getBoundingClientRect();
					menu.style.right = Math.max(0,document.documentElement.clientWidth - rect.right) + 'px';
					menu.style.top = rect.bottom + 'px';
					menu.style.bottom = 'auto';
					if (window.innerHeight - rect.bottom < 80 && rect.top > 80) {
						menu.style.top = 'auto'; menu.style.bottom = (window.innerHeight - rect.top) + 'px';
					}
					if (button.closest('.picture-split')) {
						menu.style.maxHeight = Math.max(0,(menu.style.top === 'auto' ? rect.top : window.innerHeight - rect.bottom) - 12) + 'px';
					}
					return;
				} else if (button.hasAttribute('data-recipient')) {
					value = 'recipient:' + button.closest('header').querySelector('.card').dataset.card + ':' + button.dataset.recipient;
				} else if (button.hasAttribute('data-details')) {
					value = 'details:' + button.dataset.details;
				} else if (button.hasAttribute('data-save-attachment') || button.hasAttribute('data-unlock')) {
					const owner = button.closest('.message-details').dataset.message;
					value = button.hasAttribute('data-unlock') ? 'unlock:' + owner : 'attachment:' + owner + ':' + button.dataset.saveAttachment;
				} else if (button.dataset.pictures) {
					if (!button.dataset.host) button.closest('.picture-banner').hidden = true;
					value = 'pictures:' + button.dataset.pictures + ':' + (button.dataset.host ? 'host:' + button.dataset.host : 'once');
				} else if (button === toggle) {
					if (toggle.disabled) return;
					const top = header.getBoundingClientRect().top;
					frame.hidden = responses.hidden = !frame.hidden;
					toggle.setAttribute('aria-expanded', String(!frame.hidden));
					value = frame.hidden ? 'fold' : 'unfold';
					if (!frame.hidden) frame.measureBody();
					keepAt(header,top);
				} else if (button.dataset.fold) {
					const cardHeader = button.closest('header'), top = cardHeader.getBoundingClientRect().top;
					button.closest('article').querySelector('.reader-controls').remove();
					button.closest('article').querySelector('.message-body').remove();
					cardHeader.querySelector('.actions').remove();
					for (const addresses of cardHeader.querySelectorAll('.header-addresses')) addresses.remove();
					button.setAttribute('aria-expanded','false');
					const snippet = button.querySelector('.snippet');
					snippet.textContent = snippet.dataset.preview;
					value = 'fold:' + button.dataset.fold;
					delete button.dataset.fold;
					keepAt(cardHeader,top);
				} else if (button.dataset.card) {
					const top = Math.round(button.getBoundingClientRect().top);
					value = 'card:' + button.dataset.card + ':' + top;
				} else value = 'response:' + button.dataset.response + ':' + (button.closest('.actions').dataset.owner ?? '');
				button.closest('[popover]')?.hidePopover();
				window.invokeCSharpAction(JSON.stringify({id:window.doodleMailDocument,value}));
			});
			const syncStrip = (nodes,end,markup) => {
				const template = document.createElement('template');
				template.innerHTML = markup;
				const key = node => (node.matches('.card') ? node : node.querySelector('.card')).dataset.card;
				const existing = new Map(nodes.map(node => [key(node),node]));
				const incoming = new Set(Array.from(template.content.children,key));
				for (const [id,node] of existing) if (!incoming.has(id)) node.remove();
				let next = nodes.find(node => node.isConnected) ?? end;
				for (let node of Array.from(template.content.children)) {
					const old = existing.get(key(node));
					if (old && old.querySelector('.search-label')?.textContent !== node.querySelector('.search-label')?.textContent)
						old.querySelector('.stamp').replaceWith(node.querySelector('.stamp').cloneNode(true));
					if (old && old.tagName === node.tagName && old.querySelector('iframe')) node = old;
					else if (old?.matches('button.card') && node.matches('button.card')) {
						const snippet = old.querySelector('.snippet'), updated = node.querySelector('.snippet');
						if (snippet.dataset.preview !== updated.dataset.preview) {
							snippet.dataset.preview = updated.dataset.preview;
							if (!old.hasAttribute('aria-busy')) snippet.textContent = updated.textContent;
						}
						for (const selector of ['strong','time']) {
							const text = node.querySelector(selector).textContent, label = old.querySelector(selector);
							if (label.textContent !== text) label.textContent = text;
						}
						node = old;
					}
					else if (old) { if (next === old) next = old.nextElementSibling; old.remove(); }
					node.classList.add('conversation-ui');
					if (node !== next) {
						if (node.parentNode === document.body && document.body.moveBefore) document.body.moveBefore(node,next);
						else document.body.insertBefore(node,next);
					}
					next = node.nextElementSibling;
				}
			};
			let lastHeader, lastDetails;
			window.setConversation = (before, after, active, details, focus, expanded, collapsible, headerTop = 0) => {
				if (staged) {
					const old = frame.closest('article'), s = staged;
					headerTop = (s.button.closest('header') ?? s.button).getBoundingClientRect().top;
					(s.button.closest('article') ?? s.button).remove();
					frame.removeAttribute('id');
					header.removeAttribute('id'); responses.removeAttribute('id');
					toggle.dataset.card = toggle.dataset.fold = responses.dataset.owner = s.previous;
					responses.replaceChildren();
					old.classList.add('conversation-ui');
					frame = s.body; frame.id = 'message';
					header = section('active-header'); responses = section('responses');
					responses.classList.add('actions');
					s.article.removeAttribute('style');
					lastHeader = lastDetails = null; staged = null;
				}
				const primary = frame.closest('article'), rows = Array.from(document.body.children);
				const pivot = rows.indexOf(primary);
				syncStrip(rows.slice(0,pivot),primary,before); syncStrip(rows.slice(pivot+1),null,after);
				if (lastHeader !== active) {
					lastHeader = active;
					header.innerHTML = active;
					header.append(responses);
					toggle = header.querySelector('button');
				}
				if (lastDetails !== details) {
					lastDetails = details;
					const controls = controlsFor(frame);
					controls.querySelector('.message-details')?.remove();
					controls.insertAdjacentHTML('afterbegin',details);
				}
				for (const button of document.querySelectorAll('.attachment > button'))
					button.popoverTargetElement = button.nextElementSibling;
				toggle.disabled = !collapsible;
				frame.hidden = responses.hidden = !expanded;
				toggle.setAttribute('aria-expanded',String(expanded));
				for (const bar of document.querySelectorAll('.actions')) {
					if (bar.childElementCount) continue;
					for (const [label, command] of [['Reply','reply'],['Reply all','reply-all'],['Forward','forward']]) {
						const button = document.createElement('button');
						const icon = document.createElement('i'), text = document.createElement('span');
						if (command === 'forward') icon.className = 'forward-icon';
						icon.style.setProperty('--glyph',`url(${readerIcons[command]})`);
						text.textContent = label; button.setAttribute('aria-label',label); button.title = label;
						button.append(icon,text); bar.append(button);
						if (command !== 'forward') {
							button.dataset.response = command;
							continue;
						}
						const arrow = document.createElement('b'), menu = document.createElement('div');
						arrow.className = 'chevron'; button.append(arrow);
						menu.id = 'forward-' + (bar.dataset.owner ?? 'active'); menu.popover = 'auto';
						bar.append(menu); button.popoverTargetElement = menu;
						for (const [caption, kind] of [['Forward','forward'],['Forward as attachment','forward-attachment']]) {
							const option = document.createElement('button');
							option.textContent = caption; option.dataset.response = kind; menu.append(option);
						}
					}
				}
				for (const other of document.querySelectorAll('article.conversation-ui iframe')) {
					if (other.dataset.observed) continue;
					other.dataset.observed = 'true';
					if (focus && (other.compareDocumentPosition(frame) & Node.DOCUMENT_POSITION_FOLLOWING)) awaitingReveal.add(other);
					const setup = () => {
						if (other.contentDocument?.URL !== 'about:srcdoc') return;
						window.secureReaderFrame(other.contentDocument);
						fit(other);
						if (awaitingReveal.delete(other)) keepAt(header,headerTop);
					};
					other.addEventListener('load',setup,{once:true});
				}
				if (focus) keepAt(header,headerTop);
				window.observeBadges(false);
			};
			window.enableResponses = enabled => { for (const b of document.querySelectorAll('.actions button')) b.disabled = !enabled; };
			const fit = element => {
				const inner = element.contentDocument;
				element.setAttribute('scrolling','no');
				inner.documentElement.style.setProperty('overflow-y','hidden','important');
				const measure = () => {
					if (!element.isConnected || element.hidden || matchMedia('print').matches) return;
					const y = window.scrollY;
					const {bottom,height} = element.getBoundingClientRect();
					element.style.setProperty('--body-height','1px');
					// Only the root reports the zoomed height in the outer document's CSS pixels.
					element.style.setProperty('--body-height', inner.documentElement.scrollHeight + 'px');
					const delta = bottom <= 0 ? element.getBoundingClientRect().height - height : 0;
					window.scrollTo(0,y + delta);
				};
				const observer = new ResizeObserver(measure);
				observer.observe(inner.body);
				inner.addEventListener('load',measure,true);
				element.measureBody = measure;
				measure();
			};
			fit(frame);
			frame.dataset.observed = 'true';
			""";

		/// <summary>
		/// Suppresses browser menus, drag-out, drop navigation and default link actions before exposing the reader.
		/// </summary>
		/// <remarks>
		/// Events in the frame do not bubble through the outer document. Install listeners from the trusted host
		/// on both documents without enabling scripts in the frame or disabling normal text selection and copy.
		/// </remarks>
		internal const string RestrictInteraction = """
			const inner = document.getElementById('message')?.contentDocument;
			if (!inner?.body || inner.URL !== 'about:srcdoc') return false;
			const readerLink = node => (node?.nodeType === 3 ? node.parentElement : node)?.closest?.('a[data-reader-link]');
			const post = value => window.invokeCSharpAction(JSON.stringify({id: window.doodleMailDocument, value}));
			const hostInput = typeof installHostInput === 'function';
			const restrict = target => {
				const cancel = event => event.preventDefault();
				for (const type of ['contextmenu','dragstart','dragenter','dragover','drop','submit'])
					target.addEventListener(type, cancel, true);
				const cancelLink = event => {
					const link = readerLink(event.target);
					if (!link) return;
					event.preventDefault();
					if (!hostInput && event.isTrusted && event.type === 'click' && event.button === 0 && link.dataset.readerLink)
						post(link.dataset.readerLink);
				};
				target.addEventListener('click', cancelLink, true);
				target.addEventListener('auxclick', cancelLink, true);
			};
			let bodyZoom = 1, darkText = null;
			const styleBody = inner => {
				const root = inner.documentElement, frame = inner.defaultView.frameElement;
				root.style.setProperty('--reader-zoom',bodyZoom);
				if (darkText !== null && frame.hasAttribute('data-plain-text')) {
					root.classList.toggle('doodlemail-dark',darkText);
					inner.head.querySelector('meta[name="color-scheme"]').content = darkText ? 'dark' : 'light';
				}
			};
			window.setReaderAppearance = (theme,dark,zoom) => {
				const style = document.documentElement.style;
				for (const [name,value] of Object.entries(theme)) style.setProperty('--' + name,value);
				style.colorScheme = dark ? 'dark' : 'light';
				const resized = bodyZoom !== zoom;
				bodyZoom = zoom;
				darkText = dark;
				for (const frame of document.querySelectorAll('iframe')) {
					if (frame.contentDocument?.URL !== 'about:srcdoc') continue;
					styleBody(frame.contentDocument);
					if (resized) frame.measureBody?.();
				}
			};
			window.secureReaderFrame = inner => {
				styleBody(inner);
				for (const link of inner.querySelectorAll('a[data-reader-link]')) {
					link.setAttribute('role','link');
					link.tabIndex = 0;
					link.title = link.dataset.readerLink;
				}
				if (hostInput)
					installHostInput(inner, readerLink, post);
				// Offscreen WebKitGTK paints the document but Avalonia owns the desktop cursor.
				for (const type of ['pointerover','pointerout']) {
					inner.addEventListener(type, event => {
						if (hostInput || !readerLink(event.target) || readerLink(event.relatedTarget)) return;
						post(type === 'pointerover' ? 'link-enter' : 'link-leave');
					}, true);
				}
				inner.addEventListener('keydown', event => {
					const link = readerLink(event.target);
					if (!link || event.key !== 'Enter') return;
					event.preventDefault();
					if (!hostInput && event.isTrusted && !event.repeat) post(link.dataset.readerLink);
				}, true);
				restrict(inner);
			};
			restrict(document);
			window.secureReaderFrame(inner);
			return true;
			""";

		/// <summary>
		/// Hit-tests trusted offscreen host input from outside the frame. WebKitGTK does not dispatch script
		/// event listeners in a sandbox without allow-scripts, even when the parent registered them.
		/// </summary>
		internal const string OffscreenInteraction = """
			const installHostInput = (inner, readerLink, post) => {
				const frame = inner.defaultView.frameElement;
				// WebKitGTK cannot place its tooltip popup beside an offscreen window (Gdk-CRITICAL in move_to_rect);
				// the host shows the destination in its own tooltip instead.
				for (const link of inner.querySelectorAll('a[data-reader-link]'))
					link.removeAttribute('title');
				let pressed, startX, startY, hovering = null;
				frame.doodleReaderInput = (kind, u, v) => {
					if (kind === 'enter') {
						const link = document.activeElement === frame && readerLink(inner.activeElement);
						if (link) post(link.dataset.readerLink);
						return;
					}
					const x = u * window.innerWidth, y = v * window.innerHeight;
					const rect = frame.getBoundingClientRect();
					const link = document.elementFromPoint(x, y) === frame && readerLink(inner.elementFromPoint(
						(x - rect.left) * frame.contentWindow.innerWidth / rect.width,
						(y - rect.top) * frame.contentWindow.innerHeight / rect.height));
					if ((link || null) !== hovering) {
						hovering = link || null;
						post(hovering ? 'link-enter ' + hovering.dataset.readerLink : 'link-leave');
					}
					if (kind === 'press') {
						pressed = link; startX = x; startY = y;
					} else if (kind === 'release') {
						if (link && pressed === link && Math.hypot(x - startX, y - startY) < 5 && inner.getSelection()?.isCollapsed)
							post(link.dataset.readerLink);
						pressed = null;
					} else if (!link || link !== pressed || Math.hypot(x - startX, y - startY) >= 5) {
						pressed = null;
					}
				};
				window.doodleReaderInput = (kind,u,v) => {
					const target = kind === 'enter' ? document.activeElement : document.elementFromPoint(u*innerWidth,v*innerHeight);
					const previous = window.lastInputFrame;
					if (previous && previous !== target) previous.doodleReaderInput?.('move',-1,-1);
					if (kind === 'move') {
						const recipient = target?.closest('[data-recipient]');
						if (recipient !== window.hoveredRecipient) {
							if (recipient) post('recipient-tip:' + recipient.closest('header').querySelector('.card').dataset.card + ':' + recipient.dataset.recipient);
							else if (window.hoveredRecipient) post('link-leave');
							window.hoveredRecipient = recipient;
						}
					}
					window.lastInputFrame = target?.tagName === 'IFRAME' ? target : null;
					window.lastInputFrame?.doodleReaderInput?.(kind,u,v);
				};
			};

			""";

		/// <summary>
		/// Measures the whole frame at its print width, including headers normally hidden on screen.
		/// </summary>
		internal const string PreparePrint = """
			const frame = document.getElementById('message');
			if (!frame?.contentDocument?.body) return false;
			const measure = () => {
				const root = frame.contentDocument.documentElement;
				const headers = frame.contentDocument.getElementById('doodlemail-print-headers');
				const zoom = root.style.getPropertyValue('--reader-zoom');
				root.style.setProperty('--reader-zoom','1');
				if (headers) headers.style.display = 'block';
				frame.style.width = 'var(--print-width)';
				frame.style.height = '1px';
				frame.getBoundingClientRect();
				frame.style.setProperty('--print-height', root.scrollHeight + 'px');
				frame.style.removeProperty('width');
				frame.style.removeProperty('height');
				root.style.setProperty('--reader-zoom',zoom);
				if (headers) headers.style.removeProperty('display');
			};
			window.onbeforeprint = measure;
			measure();
			return true;
			""";

		/// <summary>
		/// Wraps prepared reader markup in an isolated frame, substituting only available in-memory raster images.
		/// </summary>
		/// <remarks>
		/// The input is the output of the MIME reader, not raw authored HTML. The parser runs without a loader;
		/// neither an image key nor a link is resolved against a filesystem or network location.
		/// Same-origin access permits trusted host code to read the selection; the frame cannot run scripts.
		/// </remarks>
		/// <param name="html">Styled, prepared message body with reader image keys.</param>
		/// <param name="images">Available embedded or downloaded images indexed by document key.</param>
		/// <param name="plainText">True to set the frame's color scheme for converted plain text.</param>
		/// <param name="dark">True to select the dark reader theme.</param>
		/// <param name="interactive">True to preserve eligible link destinations and picture keys for reader actions.</param>
		/// <returns>A complete HTML document containing the isolated message frame.</returns>
		internal static string Build (string html, IReadOnlyDictionary<string, ReaderImage> images, bool plainText, bool dark, bool interactive = false)
		{
			return BuildWithFrame (html, images, plainText, dark, interactive, out _);
		}

		/// <summary>
		/// Builds the document and returns its isolated frame markup for reuse while this conversation remains open.
		/// </summary>
		/// <remarks>
		/// The sender header and its controls are outside the body sandbox. Message markup cannot draw there
		/// or invoke the header's message details action.
		/// </remarks>
		/// <param name="html">Styled, prepared message body, not raw authored HTML.</param>
		/// <param name="images">In-memory images keyed by body references. Unresolved image sources are removed.</param>
		/// <param name="plainText">True to set the frame's color scheme for converted plain text.</param>
		/// <param name="dark">True to select the dark reader theme.</param>
		/// <param name="interactive">True to expose eligible links and picture keys to the host without enabling navigation.</param>
		/// <param name="frameMarkup">Receives a reusable copy of the body frame without the primary frame's element ID.</param>
		/// <param name="conversation">True to wrap the primary frame in an article with room for reader controls.</param>
		/// <returns>The complete outer document with the primary message frame.</returns>
		internal static string BuildWithFrame (string html, IReadOnlyDictionary<string, ReaderImage> images, bool plainText, bool dark, bool interactive, out string frameMarkup, bool conversation = false)
		{
			using var document = new HtmlParser ().ParseDocument (html);

			foreach (var element in document.QuerySelectorAll ("img")) {
				string? key = element.GetAttribute ("src");

				element.RemoveAttribute ("srcset");
				element.RemoveAttribute ("data-picture-key");

				if (interactive && Guid.TryParseExact (key, "N", out _))
					element.SetAttribute ("data-picture-key", key!);

				if (key != null && (Guid.TryParseExact (key, "N", out _) || key.StartsWith ("cid:", StringComparison.OrdinalIgnoreCase)) &&
					images.TryGetValue (key, out var image) &&
					image.MimeType is "image/png" or "image/jpeg" or "image/gif" or "image/webp" or "image/bmp" or "image/avif") {
					element.SetAttribute ("src", $"data:{image.MimeType};base64,{Convert.ToBase64String (image.Bytes)}");
				} else {
					element.RemoveAttribute ("src");
				}
			}

			// Plain-text conversion can produce links too. The sandbox alone permits navigation of the frame itself.
			foreach (var element in document.QuerySelectorAll ("[href], [download], [ping], [data-reader-link]")) {
				element.RemoveAttribute ("data-reader-link");

				if (interactive && element.LocalName == "a" && ReaderLink.Destination (element.GetAttribute ("href")) is { } destination)
					element.SetAttribute ("data-reader-link", destination);

				element.RemoveAttribute ("href");
				element.RemoveAttribute ("download");
				element.RemoveAttribute ("ping");
			}

			foreach (var element in document.QuerySelectorAll ("meta[http-equiv], link, base"))
				element.Remove ();

			string scheme = plainText ? $"<meta name=\"color-scheme\" content=\"{(dark ? "dark" : "light")}\">" : "";
			string inner = "<!doctype html><html" + (plainText && dark ? " class=\"doodlemail-dark\"" : "") + "><head><meta charset=utf-8>" +
				"<meta http-equiv=\"Content-Security-Policy\" content=\"" + Policy + "\">" + scheme +
				"<style>:root{scrollbar-width:thin}@media screen{:root{zoom:var(--reader-zoom,1)!important}}:where(a[data-reader-link]){color:LinkText;text-decoration:underline}" +
				"a[data-reader-link],a[data-reader-link] *{cursor:pointer!important}</style>" + document.Head!.InnerHtml + "</head><body>" +
				document.Body!.InnerHtml + "</body></html>";

			// A fixed print measure lets the host calculate the complete wrapped height independently of the reader window.
			string frameAttributes = (plainText ? "data-plain-text " : "") + "title=\"Message content\" sandbox=\"allow-same-origin\" referrerpolicy=\"no-referrer\" srcdoc=\"" +
				WebUtility.HtmlEncode (inner) + "\"></iframe>";
			frameMarkup = "<div class=\"message-body\"><iframe " + frameAttributes + "</div>";
			string primary = "<div class=\"message-body\"><iframe id=\"message\" " + frameAttributes + "</div>";

			return "<!doctype html><html><head><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'none'; " +
				"frame-src about: 'self'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'\">" +
				"<style>:root{--print-width:170mm}html,body{height:100%;margin:0}iframe{display:block;width:100%;height:100%;border:0}" +
				"@media screen{body>.message-body{height:100%}.message-body:has(>iframe[hidden]){display:none}}" +
				"@page{margin:0;padding:12mm}" +
				"@media print{html,body{height:auto}iframe{width:var(--print-width);height:var(--print-height)}}</style></head><body>" +
				(conversation ? "<article>" + ReaderControls (null) + primary + "</article>" : primary) + "</body></html>";
		}
	}
}
