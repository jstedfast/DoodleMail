// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using AngleSharp.Html.Parser;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Builds the scriptless, sandboxed document displayed inside the native reader.
	/// </summary>
	internal static class ReaderDocument
	{
		const string Policy = "default-src 'none'; script-src 'none'; img-src data:; style-src 'unsafe-inline'; frame-src 'none'; base-uri 'none'; form-action 'none'";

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
			for (const link of inner.querySelectorAll('a[data-reader-link]')) {
				link.setAttribute('role', 'link');
				link.tabIndex = 0;
				link.title = link.dataset.readerLink;
			}
			const readerLink = node => (node?.nodeType === 3 ? node.parentElement : node)?.closest?.('a[data-reader-link]');
			const post = value => window.invokeCSharpAction(JSON.stringify({id: window.doodleMailDocument, value}));
			const hostInput = typeof installHostInput === 'function';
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
			for (const target of [document, inner]) {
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
			}
			return true;
			""";

		/// <summary>
		/// Hit-tests trusted offscreen host input from outside the frame. WebKitGTK does not dispatch script
		/// event listeners in a sandbox without allow-scripts, even when the parent registered them.
		/// </summary>
		internal const string OffscreenInteraction = """
			const installHostInput = (inner, readerLink, post) => {
				const frame = document.getElementById('message');
				// WebKitGTK cannot place its tooltip popup beside an offscreen window (Gdk-CRITICAL in move_to_rect);
				// the host shows the destination in its own tooltip instead.
				for (const link of inner.querySelectorAll('a[data-reader-link]'))
					link.removeAttribute('title');
				let pressed, startX, startY, hovering = null;
				window.doodleReaderInput = (kind, u, v) => {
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
				if (headers) headers.style.display = 'block';
				frame.style.width = 'var(--print-width)';
				frame.style.height = '1px';
				frame.getBoundingClientRect();
				frame.style.setProperty('--print-height', root.scrollHeight + 'px');
				frame.style.removeProperty('width');
				frame.style.removeProperty('height');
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
		internal static string Build (string html, IReadOnlyDictionary<string, ReaderImage> images, bool plainText, bool dark, bool interactive = false)
		{
			using var document = new HtmlParser ().ParseDocument (html);

			foreach (var element in document.QuerySelectorAll ("img")) {
				string? key = element.GetAttribute ("src");

				element.RemoveAttribute ("srcset");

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
			string inner = "<!doctype html><html" + (dark ? " class=\"doodlemail-dark\"" : "") + "><head><meta charset=utf-8>" +
				"<meta http-equiv=\"Content-Security-Policy\" content=\"" + Policy + "\">" + scheme +
				"<style>:root{scrollbar-width:thin}:where(a[data-reader-link]){color:LinkText;text-decoration:underline}" +
				"a[data-reader-link],a[data-reader-link] *{cursor:pointer!important}</style>" + document.Head!.InnerHtml + "</head><body>" +
				document.Body!.InnerHtml + "</body></html>";

			// A fixed print measure lets the host calculate the complete wrapped height independently of the reader window.
			return "<!doctype html><html><head><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'none'; " +
				"frame-src about: 'self'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'\">" +
				"<style>:root{--print-width:170mm}html,body{height:100%;margin:0}iframe{display:block;width:100%;height:100%;border:0}" +
				"@page{margin:0;padding:12mm}" +
				"@media print{html,body{height:auto}html{zoom:1!important}iframe{width:var(--print-width);height:var(--print-height)}}</style></head><body>" +
				"<iframe id=\"message\" title=\"Message content\" sandbox=\"allow-same-origin\" referrerpolicy=\"no-referrer\" srcdoc=\"" +
				WebUtility.HtmlEncode (inner) + "\"></iframe></body></html>";
		}
	}
}
