// SPDX-License-Identifier: GPL-3.0-only
// The HTML message editor hosted by Doodle Mail's HtmlEditor control. The host calls the functions on
// window.editor and receives JSON messages ({ type: ... }) through window.doodleMail.postMessage.
"use strict";

(function () {
	const root = document.getElementById("editor");
	const printHeader = document.getElementById("print-header");
	const printPlain = document.getElementById("print-plain");
	const BLOCKS = "div,p,li,h1,h2,h3,h4,h5,h6,blockquote,pre,td,th";
	const options = { ordinals: true, dashes: true, fractions: true, bullets: true, numbering: true, lines: true, emoji: true };
	let pendingSize = null;
	let stateTimer = 0;
	let changeTimer = 0;
	let emojiOpen = false;
	let suggestionsVisible = false;
	let busy = false;
	let composer = false;
	let signature = null;
	let signatureHtml = "";

	function post (message) {
		window.doodleMail.postMessage (message);
	}

	function exec (command, value) {
		return document.execCommand (command, false, value === undefined || value === null ? "" : value);
	}

	function escapeHtml (text) {
		return String (text).replace (/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", "\"": "&quot;", "'": "&#39;" })[c]);
	}

	function selection () {
		const sel = getSelection ();
		return sel.rangeCount && root.contains (sel.getRangeAt (0).commonAncestorContainer) ? sel : null;
	}

	function elementOf (node) {
		return node && node.nodeType !== 1 ? node.parentElement : node;
	}

	function blockOf (node) {
		for (let n = elementOf (node); n && n !== root; n = n.parentElement) {
			if (n.matches (BLOCKS))
				return n;
		}
		return null;
	}

	function closest (node, name) {
		for (let n = elementOf (node); n && n !== root; n = n.parentElement) {
			if (n.nodeName === name)
				return n;
		}
		return null;
	}

	function normalize (text) {
		return text.replace (/ /g, " ");
	}

	// Text in the caret's text node immediately before a collapsed caret, or null.
	function textBefore (limit) {
		const sel = selection ();
		if (!sel || !sel.isCollapsed || sel.anchorNode.nodeType !== 3)
			return null;
		const offset = sel.anchorOffset;
		return normalize (sel.anchorNode.data.slice (Math.max (0, offset - limit), offset));
	}

	function selectBefore (start, end) {
		const sel = getSelection ();
		const node = sel.anchorNode, offset = sel.anchorOffset;
		const range = document.createRange ();
		range.setStart (node, offset - start);
		range.setEnd (node, offset - end);
		sel.removeAllRanges ();
		sel.addRange (range);
	}

	function moveForward (count) {
		const sel = getSelection ();
		sel.collapseToEnd ();
		for (let i = 0; i < count; i++)
			sel.modify ("move", "forward", "character");
	}

	function caretRect () {
		const sel = selection ();
		if (!sel)
			return null;
		const range = sel.getRangeAt (0).cloneRange ();
		range.collapse (false);
		let rect = range.getBoundingClientRect ();
		if (!rect || (rect.x === 0 && rect.y === 0 && rect.height === 0)) {
			const element = elementOf (range.startContainer);
			rect = element ? element.getBoundingClientRect () : null;
		}
		return rect;
	}

	// Formatting state

	function queryState (command) {
		try {
			return document.queryCommandState (command);
		} catch {
			return false;
		}
	}

	function selectedLink () {
		const sel = selection ();
		if (!sel)
			return null;
		const range = sel.getRangeAt (0);
		let link = closest (range.startContainer, "A") || closest (range.commonAncestorContainer, "A");
		if (!link && !range.collapsed && range.startContainer.nodeType === 1)
			link = closest (range.startContainer.childNodes[range.startOffset], "A");
		if (!link && !range.collapsed && range.startContainer.nodeType === 3 && range.startOffset === range.startContainer.length)
			link = closest (range.startContainer.nextSibling, "A");
		if (!link)
			return null;
		const end = document.createRange ();
		end.selectNode (link);
		return range.collapsed || end.compareBoundaryPoints (Range.END_TO_END, range) >= 0 ? link : null;
	}

	function currentState () {
		const sel = selection ();
		if (!sel)
			return null;
		let element = elementOf (sel.getRangeAt (0).startContainer);
		if (!element || element === root.parentElement)
			element = root;
		const style = getComputedStyle (element);
		const block = blockOf (element) || root;
		const family = style.fontFamily.split (",")[0].trim ().replace (/^["']|["']$/g, "");
		const points = pendingSize && sel.isCollapsed ? pendingSize : Math.round (parseFloat (style.fontSize) * 0.75 * 2) / 2;
		return {
			type: "state",
			bold: queryState ("bold"), italic: queryState ("italic"), underline: queryState ("underline"),
			strike: queryState ("strikeThrough"), subscript: queryState ("subscript"), superscript: queryState ("superscript"),
			bullets: queryState ("insertUnorderedList"), numbering: queryState ("insertOrderedList"),
			family: family, size: points, link: selectedLink () !== null, empty: sel.isCollapsed,
			align: getComputedStyle (block).textAlign, rtl: getComputedStyle (block).direction === "rtl",
			color: hexColor (style.color)
		};
	}

	function hexColor (css) {
		const parts = /rgba?\((\d+),\s*(\d+),\s*(\d+)/.exec (css);
		return parts ? "#" + parts.slice (1, 4).map (n => (+n).toString (16).padStart (2, "0")).join ("") : "";
	}

	function scheduleState () {
		if (stateTimer)
			return;
		stateTimer = setTimeout (() => {
			stateTimer = 0;
			const state = currentState ();
			if (state)
				post (state);
		}, 20);
	}

	function scheduleChange () {
		if (changeTimer)
			return;
		changeTimer = setTimeout (() => {
			changeTimer = 0;
			post ({ type: "changed" });
		}, 50);
	}

	// Font sizes: Chromium only applies the HTML 1-7 scale, so apply size 7 and rewrite it to points.

	function fixPendingSizes () {
		if (!pendingSize)
			return;
		for (const element of root.querySelectorAll ("[style*='xxx-large']")) {
			if (element.style.fontSize === "xxx-large")
				element.style.fontSize = pendingSize + "pt";
		}
		for (const element of root.querySelectorAll ("font[size='7']")) {
			element.removeAttribute ("size");
			element.style.fontSize = pendingSize + "pt";
		}
	}

	function applyFontSize (points) {
		pendingSize = points;
		exec ("fontSize", "7");
		fixPendingSizes ();
		if (!getSelection ().isCollapsed)
			pendingSize = null;
	}

	// Blocks

	function ensureBlocks () {
		const sel = selection ();
		if (!sel)
			return;
		const range = sel.getRangeAt (0);
		for (const node of [range.startContainer, range.endContainer]) {
			if (node === root || !blockOf (node)) {
				exec ("formatBlock", "div");
				return;
			}
		}
	}

	function selectedBlocks () {
		ensureBlocks ();
		const sel = selection ();
		if (!sel)
			return [];
		const range = sel.getRangeAt (0);
		const blocks = new Set ();
		const add = node => {
			const block = blockOf (node);
			if (block)
				blocks.add (block);
		};
		add (range.startContainer.nodeType === 1 && range.startContainer.childNodes[range.startOffset] || range.startContainer);
		if (!range.collapsed) {
			const walker = document.createTreeWalker (root, NodeFilter.SHOW_TEXT | NodeFilter.SHOW_ELEMENT);
			for (let node = walker.nextNode (); node; node = walker.nextNode ()) {
				if ((node.nodeType === 3 || node.nodeName === "BR" || node.nodeName === "IMG") && range.intersectsNode (node))
					add (node);
			}
		}
		const list = [...blocks];
		return list.filter (block => !list.some (other => other !== block && block.contains (other)));
	}

	function applyStyle (name) {
		const headings = { "Heading 1": ["h1", "21pt"], "Heading 2": ["h2", "18pt"], "Heading 3": ["h3", "15pt"] };
		const reset = () => {
			for (const block of selectedBlocks ()) {
				for (const target of [block, closest (block, "BLOCKQUOTE")]) {
					if (!target)
						continue;
					for (const property of ["margin", "font-size", "font-style", "font-weight"])
						target.style.removeProperty (property);
					if (!target.getAttribute ("style"))
						target.removeAttribute ("style");
				}
			}
		};
		if (name !== "Clear formatting")
			reset ();
		if (headings[name]) {
			exec ("formatBlock", headings[name][0]);
			for (const block of selectedBlocks ()) {
				block.style.margin = "0";
				block.style.fontSize = headings[name][1];
			}
		} else if (name === "Quote") {
			exec ("formatBlock", "blockquote");
			for (const block of selectedBlocks ()) {
				const quote = closest (block, "BLOCKQUOTE") || block;
				quote.style.margin = "4px 0 4px 20px";
				quote.style.fontStyle = "italic";
			}
		} else if (name === "Normal") {
			exec ("formatBlock", "div");
			reset ();
		} else if (name === "Clear formatting") {
			const sel = selection ();
			if (!sel)
				return;
			if (sel.isCollapsed) {
				const blocks = selectedBlocks ();
				const saved = sel.getRangeAt (0).cloneRange ();
				for (const block of blocks) {
					const range = document.createRange ();
					range.selectNodeContents (block);
					sel.removeAllRanges ();
					sel.addRange (range);
					exec ("removeFormat");
					exec ("unlink");
				}
				sel.removeAllRanges ();
				sel.addRange (saved);
				exec ("formatBlock", "div");
				for (const block of selectedBlocks ()) {
					block.removeAttribute ("style");
					block.removeAttribute ("dir");
				}
			} else {
				exec ("removeFormat");
			}
		}
		pendingSize = null;
		scheduleState ();
	}

	// Automatic formatting

	function isOpener (c) {
		return c === undefined || /\s/.test (c) || "([\"'".includes (c);
	}

	function listMarker () {
		const sel = selection ();
		if (!sel || !sel.isCollapsed)
			return false;
		const block = blockOf (sel.anchorNode);
		if (closest (sel.anchorNode, "LI"))
			return false;
		const container = block || root;
		const text = normalize (container.textContent);
		const command = (text === "* " || text === "- ") && options.bullets ? "insertUnorderedList" :
			text === "1. " && options.numbering ? "insertOrderedList" : null;
		if (!command || sel.anchorNode.nodeType !== 3 || sel.anchorOffset !== sel.anchorNode.length)
			return false;
		const range = document.createRange ();
		range.selectNodeContents (container);
		sel.removeAllRanges ();
		sel.addRange (range);
		exec ("delete");
		exec (command);
		return true;
	}

	function fraction () {
		const before = textBefore (5);
		if (!options.fractions || before === null || closest (getSelection ().anchorNode, "A"))
			return false;
		const typed = before.slice (0, -1);
		const value = { "1/2": "½", "1/4": "¼", "3/4": "¾" }[typed.slice (-3)];
		if (!value || (typed.length >= 4 && !isOpener (typed[typed.length - 4])))
			return false;
		selectBefore (4, 1);
		exec ("insertText", value);
		moveForward (1);
		return true;
	}

	function ordinal () {
		const before = textBefore (129);
		if (!options.ordinals || before === null || closest (getSelection ().anchorNode, "A"))
			return false;
		const match = /(^|[\s(["'])(\d+)(st|nd|rd|th)$/i.exec (before.slice (0, -1));
		if (!match || (match.index === 0 && match[1] === "" && before.length === 129))
			return false;
		const digits = match[2];
		const last = digits[digits.length - 1];
		const expected = digits.length > 1 && digits[digits.length - 2] === "1" ? "th" : ({ "1": "st", "2": "nd", "3": "rd" })[last] || "th";
		if (match[3].toLowerCase () !== expected)
			return false;
		selectBefore (3, 1);
		exec ("superscript");
		moveForward (1);
		return true;
	}

	function dash () {
		const before = textBefore (2);
		if (!options.dashes || before !== "--")
			return false;
		selectBefore (2, 0);
		exec ("insertText", "—");
		return true;
	}

	function horizontalLine () {
		const sel = selection ();
		if (!options.lines || !sel || !sel.isCollapsed || closest (sel.anchorNode, "LI"))
			return false;
		const container = blockOf (sel.anchorNode) || root;
		const text = normalize (container.textContent);
		if ((text !== "---" && text !== "—-") || textBefore (1) !== "-")
			return false;
		const range = document.createRange ();
		range.selectNodeContents (container);
		sel.removeAllRanges ();
		sel.addRange (range);
		exec ("delete");
		exec ("insertHorizontalRule");
		return true;
	}

	const urlPattern = /(?:(?:https?|ftp):\/\/|www\.|mailto:)[^\s<>"]+|[\w.+-]+@[\w-]+(?:\.[\w-]+)+/i;

	function completeUrl () {
		const sel = selection ();
		if (!sel || !sel.isCollapsed || sel.anchorNode.nodeType !== 3 || closest (sel.anchorNode, "A"))
			return false;
		const node = sel.anchorNode, offset = sel.anchorOffset;
		const after = node.data.charAt (offset);
		if (after && !/\s/.test (normalize (after)))
			return false;
		const before = normalize (node.data.slice (0, offset));
		const word = /\S*$/.exec (before)[0];
		const match = urlPattern.exec (word);
		if (!match)
			return false;
		let text = match[0].replace (/[.,;:!?)\]'"]+$/, "");
		if (!text)
			return false;
		let href = text;
		if (/^www\./i.test (href))
			href = "http://" + href;
		else if (!/^[a-z]+:/i.test (href))
			href = "mailto:" + href;
		if (!/^(https?|ftp|mailto):/i.test (href))
			return false;
		const start = offset - word.length + match.index;
		const range = document.createRange ();
		range.setStart (node, start);
		range.setEnd (node, start + text.length);
		const tail = offset - (start + text.length);
		sel.removeAllRanges ();
		sel.addRange (range);
		exec ("createLink", href);
		sel.collapseToEnd ();
		if (tail > 0)
			moveForward (tail);
		return true;
	}

	function emojiQuery (data) {
		if (!options.emoji || !/^[A-Za-z]$/.test (data)) {
			closeEmoji ();
			return;
		}
		const before = textBefore (32);
		const rect = caretRect ();
		if (before === null || !rect || before.indexOf (":") < 0) {
			closeEmoji ();
			return;
		}
		emojiOpen = true;
		post ({ type: "emoji", before: before, x: rect.left, y: rect.top, height: rect.height || 16 });
	}

	function closeEmoji () {
		if (emojiOpen) {
			emojiOpen = false;
			post ({ type: "emojiClose" });
		}
	}

	root.addEventListener ("input", event => {
		scheduleChange ();
		if (busy)
			return;
		fixPendingSizes ();
		if (event.inputType === "insertText" && event.data) {
			busy = true;
			try {
				if (event.data === " ")
					listMarker () || fraction () || ordinal ();
				else if (event.data === "-")
					dash ();
			} finally {
				busy = false;
			}
			emojiQuery (event.data);
		} else {
			closeEmoji ();
		}
	});

	root.addEventListener ("keydown", event => {
		const key = event.key.toLowerCase ();
		let shortcut;
		if ((event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey)
			shortcut = key === "k" ? "link" : composer && key === "s" ? "save" : null;
		else if (composer && event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey)
			shortcut = { a: "attach", l: "insertLink", p: "picture" }[key];
		else if (composer && !event.ctrlKey && !event.metaKey && !event.altKey) {
			if (key === "tab")
				shortcut = event.shiftKey ? "previous" : "next";
			else if (!event.shiftKey) {
				if (key === "escape")
					shortcut = "escape";
				else if (suggestionsVisible && (key === "arrowup" || key === "arrowdown"))
					shortcut = key === "arrowup" ? "suggestPrevious" : "suggestNext";
			}
		}
		if (typeof shortcut === "string") {
			event.preventDefault ();
			if (changeTimer) {
				clearTimeout (changeTimer);
				changeTimer = 0;
				post ({ type: "changed" });
			}
			post ({ type: "shortcut", key: shortcut });
			return;
		}
		if (event.key === "Enter" && !event.shiftKey && !event.ctrlKey && !event.altKey && !event.metaKey) {
			completeUrl ();
			if (horizontalLine ()) {
				event.preventDefault ();
				return;
			}
		} else if (event.key === " " || event.key === "Tab") {
			completeUrl ();
		}
		if (/^(Arrow|Page|Home|End|Escape|Enter)/.test (event.key)) {
			pendingSize = null;
			closeEmoji ();
		}
	});

	root.addEventListener ("mousedown", () => {
		pendingSize = null;
		closeEmoji ();
	});

	root.addEventListener ("blur", () => {
		completeUrl ();
		closeEmoji ();
	});

	root.addEventListener ("paste", event => {
		event.preventDefault ();
		const data = event.clipboardData;
		post ({ type: "paste", html: data ? data.getData ("text/html") : "", text: data ? data.getData ("text/plain") : "" });
	});

	root.addEventListener ("drop", event => event.preventDefault ());
	root.addEventListener ("dragover", event => event.preventDefault ());
	document.addEventListener ("scroll", closeEmoji, true);
	document.addEventListener ("selectionchange", scheduleState);

	// An explicitly empty alt marks a decorative picture, such as the signature mascot.
	function plainText (excludeQuotes) {
		const clone = root.cloneNode (true);
		clone.removeAttribute ("id");
		clone.removeAttribute ("contenteditable");
		for (const image of clone.querySelectorAll ("img")) {
			const alt = image.getAttribute ("alt");
			const cell = image.parentElement;
			// An empty first cell would leave a leading tab before the signature text.
			if (alt === "" && cell.matches ("td:first-child") && cell.childNodes.length === 1 && cell.nextElementSibling) {
				cell.remove ();
				continue;
			}
			image.replaceWith (document.createTextNode (image.hasAttribute ("data-doodle-cid") && alt !== "" ? "[Picture]" : alt || ""));
		}
		if (excludeQuotes) {
			for (const quote of clone.querySelectorAll ("blockquote"))
				quote.replaceWith (document.createElement ("br"));
		}
		const holder = document.createElement ("div");
		holder.style.cssText = "position:absolute;left:-100000px;top:0;width:900px";
		holder.append (clone);
		document.body.append (holder);
		const text = clone.innerText;
		holder.remove ();
		return normalize (text).replace (/\n$/, "");
	}

	function placeCaretAtStart () {
		const range = document.createRange ();
		let first = root;
		while (first.firstChild && first.firstChild.nodeType === 1 && first.firstChild.matches (BLOCKS))
			first = first.firstChild;
		range.setStart (first, 0);
		range.collapse (true);
		const sel = getSelection ();
		sel.removeAllRanges ();
		sel.addRange (range);
	}

	function focusEditor () {
		root.focus ();
		if (!selection ())
			placeCaretAtStart ();
	}

	window.editor = {
		setDefaults (settings) {
			composer = settings.composer;
			root.style.fontFamily = settings.family;
			root.style.fontSize = settings.size + "pt";
			document.documentElement.style.colorScheme = settings.dark ? "dark" : "light";
			document.body.style.background = settings.paper;
			document.body.style.color = settings.ink;
			this.tableBorder = settings.border;
			scheduleState ();
		},
		setOptions (values) {
			Object.assign (options, values);
		},
		setSuggestionsVisible (visible) {
			suggestionsVisible = visible;
		},
		setHtml (html) {
			signature = null;
			signatureHtml = "";
			root.innerHTML = html && html.trim () ? html : "<div><br></div>";
			pendingSize = null;
			placeCaretAtStart ();
			root.scrollTop = 0;
			document.scrollingElement.scrollTop = 0;
		},
		getHtml (forPrint = false) {
			// Rewrite the snapshot in an inert document. Remote draft URLs must never start a request,
			// and potentially large data URLs should never cross the bridge when saving the message.
			const inert = document.createElement ("template").content.ownerDocument;
			const copy = inert.importNode (root, true);
			for (const image of copy.querySelectorAll ("img")) {
				if (image.dataset.doodleCid)
					image.setAttribute ("src", "cid:" + image.dataset.doodleCid);
				else if (image.dataset.doodleRemote)
					image.setAttribute ("src", image.dataset.doodleRemote);
				else {
					image.remove ();
					continue;
				}
				image.removeAttribute ("data-doodle-cid");
				image.removeAttribute ("data-doodle-remote");
			}
			if (forPrint) {
				const body = inert.createElement ("div");
				body.style.fontFamily = root.style.fontFamily;
				body.style.fontSize = root.style.fontSize;
				while (copy.firstChild)
					body.append (copy.firstChild);
				return body.outerHTML;
			}
			return copy.innerHTML;
		},
		getText (excludeQuotes) {
			return plainText (!!excludeQuotes);
		},
		isBlank () {
			return !root.textContent.trim () && !root.querySelector ("img,table,hr");
		},
		focus () {
			focusEditor ();
		},
		exec (command, value) {
			focusEditor ();
			if (command === "fontSize")
				applyFontSize (value);
			else if (command === "lineHeight")
				selectedBlocks ().forEach (block => block.style.lineHeight = value);
			else if (command === "direction")
				selectedBlocks ().forEach (block => block.setAttribute ("dir", value));
			else if (command === "style")
				applyStyle (value);
			else if (command === "toggleStrike")
				exec ("strikeThrough");
			else
				exec (command, value);
			scheduleState ();
			scheduleChange ();
		},
		insertHtml (html) {
			focusEditor ();
			exec ("insertHTML", html);
		},
		insertText (text) {
			focusEditor ();
			exec ("insertText", text);
		},
		setDefaultSignature (html, response) {
			if (signature) {
				if (signature.parentNode !== root || signature.innerHTML !== signatureHtml)
					return;
			} else {
				if (!html)
					return;
				signature = document.createElement ("div");
				if (response) {
					const line = document.createElement ("div");
					line.append (document.createElement ("br"));
					root.prepend (line, signature);
					placeCaretAtStart ();
				} else {
					root.append (signature);
				}
			}
			signature.innerHTML = html;
			signatureHtml = signature.innerHTML;
		},
		insertImage (src, cid, width) {
			focusEditor ();
			exec ("insertHTML", "<img src=\"" + escapeHtml (src) + "\" data-doodle-cid=\"" + escapeHtml (cid) +
				"\" width=\"" + Math.round (width) + "\" alt=\"Picture\">");
		},
		insertTable (rows, columns) {
			focusEditor ();
			const border = escapeHtml (this.tableBorder || "#000");
			let html = "<table data-new-table=\"1\" style=\"border-collapse:collapse\"><tbody>";
			for (let r = 0; r < rows; r++) {
				html += "<tr>";
				for (let c = 0; c < columns; c++)
					html += "<td style=\"border:1px solid " + border + ";padding:4px;min-width:2em\"><br></td>";
				html += "</tr>";
			}
			html += "</tbody></table><div><br></div>";
			exec ("insertHTML", html);
			const table = root.querySelector ("table[data-new-table]");
			if (table) {
				table.removeAttribute ("data-new-table");
				const range = document.createRange ();
				range.setStart (table.querySelector ("td"), 0);
				range.collapse (true);
				getSelection ().removeAllRanges ();
				getSelection ().addRange (range);
			}
		},
		getLink () {
			const sel = selection ();
			const link = selectedLink ();
			return JSON.stringify ({
				text: link ? link.textContent : sel ? sel.toString () : "",
				href: link ? link.getAttribute ("href") : null
			});
		},
		setLink (text, href) {
			focusEditor ();
			const link = selectedLink ();
			const sel = getSelection ();
			if (link) {
				const range = document.createRange ();
				range.selectNode (link);
				sel.removeAllRanges ();
				sel.addRange (range);
			}
			exec ("insertHTML", "<a href=\"" + escapeHtml (href) + "\">" + escapeHtml (text) + "</a>");
			sel.collapseToEnd ();
		},
		removeLink () {
			focusEditor ();
			const link = selectedLink ();
			if (!link)
				return;
			const range = document.createRange ();
			range.selectNodeContents (link);
			const sel = getSelection ();
			sel.removeAllRanges ();
			sel.addRange (range);
			exec ("unlink");
		},
		textBefore (limit) {
			return textBefore (limit) || "";
		},
		completeUrl () {
			return completeUrl ();
		},
		replaceBeforeCaret (expected, text) {
			const before = textBefore (expected.length);
			if (before === null || before.toLowerCase () !== expected.toLowerCase ())
				return false;
			selectBefore (expected.length, 0);
			exec ("insertText", text);
			emojiOpen = false;
			return true;
		},
		setPrint (headerHtml, plain) {
			printHeader.innerHTML = headerHtml;
			printPlain.textContent = plain === null ? "" : plain;
			document.body.classList.toggle ("print-plain", plain !== null);
		},
		state () {
			return currentState ();
		}
	};

	exec ("defaultParagraphSeparator", "div");
	exec ("styleWithCSS", true);
}) ();
