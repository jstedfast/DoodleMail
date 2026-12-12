// SPDX-License-Identifier: GPL-3.0-only
"use strict";

const search = document.querySelector("#search");
const categories = document.querySelector("#categories");
const results = document.querySelector("#results");
const more = document.querySelector("#more");
const heading = document.querySelector("#heading");
let catalog = [], matches = [], group;

function showPage() {
    const first = results.childElementCount;
    for (const index of matches.slice(first, first + 120)) {
        const entry = catalog[index];
        const button = document.createElement("button");
        button.textContent = entry.Glyph;
        button.title = entry.Name;
        button.setAttribute("aria-label", entry.Name);
        button.addEventListener("click", () => chrome.webview.postMessage(String(index)));
        results.append(button);
    }
    more.hidden = results.childElementCount >= matches.length;
}

function filter() {
    const words = search.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
    matches = [];
    catalog.forEach((entry, index) => {
        if (words.length ? words.every(word => entry.key.includes(word)) : entry.Group === group)
            matches.push(index);
    });
    for (const button of categories.children)
        button.setAttribute("aria-pressed", String(!words.length && button.title === group));
    heading.textContent = words.length ? (matches.length ? `Search results (${matches.length})` : "No emoji found") : group;
    document.querySelector("main").scrollTop = 0;
    results.replaceChildren();
    showPage();
}

more.addEventListener("click", () => {
    const first = results.childElementCount;
    showPage();
    results.children[first]?.focus();
});
search.addEventListener("input", filter);
document.addEventListener("keydown", event => {
    if (event.key === "Escape") {
        event.preventDefault();
        chrome.webview.postMessage("close");
    }
});
chrome.webview.addEventListener("message", event => {
    if (!Array.isArray(event.data)) {
        // The host chooses the color scheme to match the compose window.
        document.documentElement.style.colorScheme = event.data.dark ? "dark" : "light";
        return;
    }
    catalog = event.data;
    const groups = new Map();
    for (const entry of catalog) {
        entry.key = `${entry.Name} ${entry.Subgroup} ${entry.Group} ${entry.Glyph} ${entry.Alias ?? ""}`.toLowerCase();
        if (!groups.has(entry.Group)) groups.set(entry.Group, entry.Glyph);
    }
    group = catalog[0].Group;
    for (const [name, glyph] of groups) {
        const button = document.createElement("button");
        button.textContent = glyph;
        button.title = name;
        button.setAttribute("aria-label", name);
        button.addEventListener("click", () => { group = name; search.value = ""; filter(); });
        categories.append(button);
    }
    filter();
    search.focus();
});
chrome.webview.postMessage("ready");
