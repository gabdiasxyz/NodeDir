"use strict";

const $ = (id) => document.getElementById(id);
const groups = [
  { key: "nodes", title: "Core Nodes", description: "Look up ports, parameters, and examples for each node." },
  { key: "cli", title: "CLI", description: "Run and inspect saved graphs from the command line." },
  { key: "syntax", title: "Syntax", description: "Look up expressions and the notation used in graph fields." },
  { key: "internals", title: "Program Internals", description: "See how NodeDir evaluates and stores graphs." },
];
const loopFamilies = [
  {
    id: "for-loop", title: "For Loop", palette: ["for-loop"],
    description: "Repeat a body a fixed number of times, with optional typed input and feedback from the last successful trip.",
    components: [
      { role: "in", title: "In", inputs: { Value: "Optional typed input, unchanged on every trip.", Iterations: "A scalar whole Number; zero skips the body." }, outputs: { Item: "The Value for this trip.", Previous: "The last successful Result, or an empty value of the inferred type." }, parameters: { Value: "Empty by default; accepts a wired value or series.", Iterations: "Defaults to 1 when unwired." } },
      { role: "metadata", title: "Metadata", outputs: { Index: "Zero-based Number.", Total: "Effective iteration count as a Number.", Name: "Always an empty String." } },
      { role: "out", title: "Out", inputs: { Result: "Optional result of the current trip, with the loop’s inferred type." }, outputs: { Result: "The last successful active result.", Failures: "IterationFailures for failed trips." } },
    ],
    examples: [
      { role: "counted-example", source: "for-loop-in", title: "Promoted repeat count example", roles: ["in"] },
      { role: "trace-example", source: "for-loop-out", title: "Index trace example", roles: ["metadata", "out"] },
    ],
  },
  {
    id: "for-each", title: "For Each", palette: ["for-each-file", "for-each-group"],
    description: "Process an ordered selection one file or named group at a time.",
    variants: [
      { role: "file", title: "File", description: "For Each File accepts Files. Each trip sees one file occurrence; Metadata Name is the file’s basename, including its extension.", example: "file-example" },
      { role: "group", title: "Group", description: "For Each Group accepts File Groups. Each trip sees one named group; In also exposes the group’s members as Files. Metadata Name is the group label.", example: "group-example" },
    ],
    components: [
      { role: "in", title: "In", inputs: { Items: "An ordered Files or File Groups selection." }, outputs: { Item: "The current file or group occurrence.", Previous: "The last successful selection in Feedback mode; starts empty.", Files: "Members of the current group (Group mode only)." }, parameters: { Type: "Files (default) or File Groups. Must match Out." } },
      { role: "metadata", title: "Metadata", outputs: { Index: "Zero-based Number.", Total: "Number of scheduled items.", Name: "File basename or group label as a String." } },
      { role: "out", title: "Out", inputs: { Result: "A Files or File Groups selection of the same type as In." }, outputs: { Result: "Successful selections collected in order, or the last successful selection in Feedback mode.", Failures: "IterationFailures for failed trips." }, parameters: { Type: "Files (default) or File Groups. Must match In.", Mode: "Collect (default) or Feedback." } },
    ],
    examples: [
      { role: "file-example", source: "for-each-in", title: "File collection example", roles: ["in", "metadata", "out"] },
      { role: "group-example", source: "for-each-group", title: "Group iteration example", roles: [], steps: [
        "Set up note.txt and second.txt as directed above. Select Files feeds both files into Group Packet as one named group.",
        "For Each In and Out both use File Groups. The loop runs once; Packets contains note.txt and second.txt, unchanged.",
      ] },
    ],
  },
];
const icons = {
  home: "M3 5h7l2 3h9v11H3z M7 13h4l4-3m-4 3 4 3",
  nodes: "M3 8h6v8H3z M15 4h6v6h-6z M15 14h6v6h-6z M9 12h3m0-5H15m-3 0v10h3",
  cli: "M3 5h18v14H3z M7 9l3 3-3 3m6 0h4",
  syntax: "M9 6 4 12l5 6m6-12 5 6-5 6m-2-14-2 16",
  internals: "m3 8 9-4 9 4-9 4z M3 12l9 4 9-4m-18 4 9 4 9-4",
  download: "M12 3v12m-4-4 4 4 4-4M5 16v4h14v-4",
};
const mobile = matchMedia("(max-width: 46rem)");
let openGroup = null;
const sourceErrors = new Map();
const topics = new Map(groups.map((group) => [group.key, []]));
const nodeCatalog = new Map();
const legacyLoopRoutes = new Map();
let guide = {};
let renderedPage;
let loaded = false;
let outlineEntries = new Map();

function make(tag, className, text) {
  const el = document.createElement(tag);
  if (className) el.className = className;
  if (text !== undefined) el.textContent = text;
  return el;
}
function record(value) { return value && typeof value === "object" && !Array.isArray(value); }
function words(value) {
  if (typeof value === "string") return value;
  if (typeof value === "number" || typeof value === "boolean") return String(value);
  if (Array.isArray(value)) return value.map(words).join(", ");
  if (record(value)) return Object.entries(value).map(([key, val]) => `${label(key)}: ${words(val)}`).join("; ");
  return "";
}
function label(key) {
  const text = key.replace(/([a-z\d])([A-Z])/g, "$1 $2").replace(/[_-]+/g, " ");
  return text.charAt(0).toUpperCase() + text.slice(1);
}
function prose(tag, text, className) {
  const el = make(tag, className);
  const source = words(text);
  const scopes = [{ el }];
  let cursor = 0;
  for (const match of source.matchAll(/(?<!`)(`+)([^\r\n]+?)\1(?!`)|\*+/gu)) {
    const [token, ticks, literal] = match;
    const scope = scopes.at(-1);
    const end = match.index + token.length;
    scope.el.append(source.slice(cursor, match.index));
    cursor = end;
    if (ticks) {
      scope.el.append(make("code", "", literal));
      continue;
    }
    // Limit emphasis to marked words or phrases, not operators, glob patterns, or path separators.
    const before = source[match.index - 1] || "";
    const after = source[end] || "";
    const wordOrPath = /[\p{L}\p{N}_/\\]/u;
    const canOpen = token.length <= 2 && !wordOrPath.test(before) && Boolean(after) && !/\s/u.test(after);
    const canClose = Boolean(before) && !/[\s\\]/u.test(before) && !wordOrPath.test(after);
    if (canClose && scope.marker === token) {
      scopes.pop();
      const formatted = make(token.length === 2 ? "strong" : "em");
      formatted.append(scope.el);
      scopes.at(-1).el.append(formatted);
    } else if (canOpen) {
      scopes.push({ marker: token, el: document.createDocumentFragment() });
    } else scope.el.append(token);
  }
  scopes.at(-1).el.append(source.slice(cursor));
  while (scopes.length > 1) {
    const unmatched = scopes.pop();
    scopes.at(-1).el.append(unmatched.marker, unmatched.el);
  }
  return el;
}
function localAsset(value) {
  if (typeof value !== "string" || !value.trim() || location.protocol === "file:") return null;
  try {
    const url = new URL(value, location.origin);
    return url.origin === location.origin && !url.username && !url.password && /^https?:$/.test(url.protocol) ? url.href : null;
  } catch { return null; }
}
function glyph(key, icon) {
  const wrap = make("span", "glyph");
  wrap.setAttribute("aria-hidden", "true");
  const ns = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(ns, "svg");
  const path = document.createElementNS(ns, "path");
  for (const [name, val] of Object.entries({ viewBox: "0 0 24 24", fill: "none", stroke: "currentColor", "stroke-width": "1.55", "stroke-linejoin": "round", "stroke-linecap": "round", focusable: "false" })) svg.setAttribute(name, val);
  path.setAttribute("d", icons[key] || icons.nodes);
  svg.append(path);
  wrap.append(svg);
  const url = localAsset(icon);
  if (url) {
    const img = make("img");
    img.alt = "";
    img.hidden = true;
    img.addEventListener("load", () => { img.hidden = false; svg.classList.add("glyph-fallback-hidden"); }, { once: true });
    img.addEventListener("error", () => img.remove(), { once: true });
    img.src = url;
    wrap.append(img);
  }
  return wrap;
}
function routeHash(key, id, anchor) {
  return "#" + (anchor ? [key, id || "", anchor] : [key, id].filter(Boolean)).map(encodeURIComponent).join("/");
}
function readRoute() {
  try {
    const [key = "home", id, anchor, extra] = location.hash.slice(1).split("/").map(decodeURIComponent);
    if (!key || key === "content") return { key: "home" };
    const legacy = key === "nodes" && legacyLoopRoutes.get(id);
    if (legacy && extra === undefined) {
      return { key, id: legacy.id, anchor: Object.hasOwn(legacy.anchors, anchor) ? legacy.anchors[anchor] : legacy.anchor };
    }
    if (key === "nodes" && id === "for-loop" && extra === undefined) {
      const formerAnchors = { inputs: "in-inputs", outputs: "out-outputs", parameters: "in-parameters", example: "counted-example", demonstration: "counted-example" };
      if (Object.hasOwn(formerAnchors, anchor)) return { key, id, anchor: formerAnchors[anchor] };
    }
    return { key, id: id || undefined, anchor, invalid: extra !== undefined };
  } catch { return { key: "", invalid: true }; }
}
function link(hash, title, className) {
  const el = make("a", className, title);
  el.href = hash;
  return el;
}
function status(message) { return make("p", "notice", message); }
function showErrors() { $("load-messages").replaceChildren(...Array.from(sourceErrors.values(), status)); }

function normalizedTopics(items, key) {
  const seen = new Set();
  return items.filter((item) => record(item) && typeof item.id === "string" && item.id.trim() && !seen.has(item.id) && seen.add(item.id))
    .map((item) => {
      const { icon, ...searchable } = item;
      const extra = key === "nodes" && Object.hasOwn(guide, item.id) ? guide[item.id] : "";
      return { ...item, title: words(item.title).trim() || item.id, search: `${words(searchable)} ${words(extra)}`.toLocaleLowerCase() };
    });
}
function configureNodeTopics(items) {
  const nodes = normalizedTopics(items, "nodes").filter(({ id }) => !id.toLowerCase().startsWith("template:"));
  for (const node of nodes) nodeCatalog.set(node.id, node);
  const memberFamilies = new Map();
  for (const family of loopFamilies) {
    const componentIds = family.components.map(({ role }) => `${family.id}-${role}`);
    const members = [...family.palette, ...componentIds];
    const primary = members.map((id) => nodeCatalog.get(id)).find(Boolean);
    if (!primary) continue;
    for (const id of members) memberFamilies.set(id, family.id);
    const search = [family.title, family.description, words(family.variants), ...members.map((id) =>
      `${id} ${nodeCatalog.get(id)?.search ?? ""} ${Object.hasOwn(guide, id) ? words(guide[id]) : ""}`)].join(" ").toLowerCase();
    const topic = { ...primary, ...family, search, category: primary.category || "Loops", loop: true };
    for (const { role } of family.components) {
      const example = family.examples.find(({ roles }) => roles.includes(role)).role;
      legacyLoopRoutes.set(`${family.id}-${role}`, { id: family.id, anchor: role, anchors: {
        overview: role, inputs: `${role}-inputs`, outputs: `${role}-outputs`, parameters: `${role}-parameters`, example, demonstration: example,
      } });
    }
    for (const { role, example } of family.variants ?? []) {
      const tableVariant = family.id === "for-each" && role === "group" ? "-group" : "";
      legacyLoopRoutes.set(`${family.id}-${role}`, { id: family.id, anchor: role, anchors: {
        overview: role, inputs: `in${tableVariant}-inputs`, outputs: `out${tableVariant}-outputs`,
        parameters: `in${tableVariant}-parameters`, example, demonstration: example,
      } });
    }
    memberFamilies.set(family.id, family.id);
    nodeCatalog.set(family.id, topic);
  }
  const ids = [...new Set(nodes.map(({ id }) => memberFamilies.get(id) ?? id))];
  topics.set("nodes", ids.map((id) => nodeCatalog.get(id)));
}
function matchingLoopAnchor(item, query) {
  if (!item.loop) return undefined;
  const wordsInQuery = query.replace(/[-_]+/g, " ").split(/\s+/);
  const candidates = [...(item.variants ?? []), ...item.components];
  const wordsTogether = wordsInQuery.join(" ");
  const named = candidates.find(({ role }) => wordsTogether.includes(`${item.title.toLowerCase()} ${role}`)) ??
    [...candidates].sort((a, b) => b.role.length - a.role.length).find(({ role }) => wordsInQuery.includes(role));
  if (named) return named.role;
  const matches = candidates.filter(({ role }) => {
    const id = `${item.id}-${role}`;
    const text = `${Object.hasOwn(guide, id) ? words(guide[id]) : ""} ${nodeCatalog.get(id)?.search ?? ""}`.toLowerCase();
    return wordsInQuery.every((word) => text.includes(word));
  });
  return matches.length === 1 ? matches[0].role : undefined;
}
function navLink(group, item, overview = false, anchor) {
  const href = routeHash(group.key, overview ? undefined : item.id, anchor);
  const el = link(href, undefined, "nav-link");
  el.append(glyph(group.key, item.icon), make(overview ? "em" : "span", "", item.title));
  return el;
}
function updateCurrent(route) {
  const topicHash = routeHash(route.key, route.id);
  $("topic-nav").querySelectorAll("a").forEach((a) => {
    if (a.hash === topicHash || a.hash === routeHash(route.key, route.id, route.anchor)) a.setAttribute("aria-current", "page");
    else a.removeAttribute("aria-current");
  });
  for (const [id, entry] of outlineEntries) {
    if (route.anchor === id) entry.link.setAttribute("aria-current", "location");
    else entry.link.removeAttribute("aria-current");
  }
}
function setGroupExpanded(group, expanded) {
  const [toggle, panel] = group.children;
  if (!expanded && panel.contains(document.activeElement)) toggle.focus();
  toggle.setAttribute("aria-expanded", String(expanded));
  panel.inert = !expanded;
}
function setOpenGroup(nav, key) {
  for (const group of nav.querySelectorAll(".nav-group")) {
    setGroupExpanded(group, group.dataset.group === key);
  }
}
function renderNav() {
  const nav = $("topic-nav");
  const route = readRoute();
  const query = $("topic-search").value.trim().toLocaleLowerCase();
  const terms = query.split(/\s+/).filter(Boolean);
  const matches = (text) => terms.every((term) => text.includes(term));
  const results = make("div");
  let count = 0;
  for (const group of groups) {
    const all = topics.get(group.key);
    const groupText = `${group.title} ${group.description}`.toLocaleLowerCase();
    const showAll = !terms.length || matches(groupText);
    const visible = showAll ? all : all.filter((item) => matches(`${groupText} ${item.search}`));
    if (!showAll && !visible.length) continue;
    count += visible.length;
    const detail = make("div", "nav-group");
    detail.dataset.group = group.key;
    const summary = make("button", "nav-group-toggle");
    summary.type = "button";
    const panel = make("div", "nav-group-panel");
    panel.id = `nav-group-${group.key}`;
    summary.setAttribute("aria-controls", panel.id);
    summary.append(glyph(group.key), group.title);
    detail.append(summary, panel);
    setGroupExpanded(detail, terms.length > 0 || group.key === openGroup);
    summary.addEventListener("click", () => {
      const key = panel.inert ? group.key : null;
      if (!terms.length) openGroup = key;
      if (key) setOpenGroup(nav, key);
      else setGroupExpanded(detail, false);
    });
    const area = make("div", "nav-children");
    if (showAll) area.append(navLink(group, { title: `${group.title} overview` }, true));
    const categories = new Map();
    for (const item of visible) {
      const category = group.key === "nodes" ? words(item.category).trim() || "Other" : "";
      if (!categories.has(category)) categories.set(category, []);
      categories.get(category).push(item);
    }
    for (const [category, items] of categories) {
      if (category) area.append(make("p", "nav-category", category));
      const list = make("ul", "nav-list");
      for (const item of items) {
        const li = make("li");
        li.append(navLink(group, item, false, terms.length ? matchingLoopAnchor(item, query) : undefined));
        list.append(li);
      }
      area.append(list);
    }
    if (!all.length) area.append(make("p", "nav-state", sourceErrors.has(group.key === "nodes" ? "catalog" : "manual") ? "Topics unavailable." : "No topics bundled."));
    panel.append(area);
    results.append(detail);
  }
  nav.replaceChildren(...results.childNodes);
  const output = $("search-status");
  output.hidden = !terms.length;
  output.textContent = !terms.length ? "" : count ? `${count} matching ${count === 1 ? "topic" : "topics"}` : nav.childElementCount ? "No matching articles." : "No matching topics.";
  updateCurrent(route);
}

function header(title, key, summary, category, group) {
  const el = $("article-header");
  if (key !== "home") {
    const breadcrumb = make("nav", "breadcrumb");
    breadcrumb.setAttribute("aria-label", "Breadcrumb");
    const divide = () => {
      const divider = make("span", "crumb-divider", "/");
      divider.setAttribute("aria-hidden", "true");
      return divider;
    };
    breadcrumb.append(link("#home", "Documentation"), divide());
    if (group) breadcrumb.append(link(routeHash(group.key), group.title));
    else breadcrumb.append(make("span", "", title));
    if (category) breadcrumb.append(divide(), make("span", "", category));
    el.append(breadcrumb);
  } else el.append(make("p", "eyebrow", "Reference manual"));
  const h = make("h1", "article-heading");
  h.tabIndex = -1;
  if (key !== "home") h.append(glyph(key, group?.icon));
  h.append(make("span", "", title));
  el.append(h);
  if (summary) el.append(prose("p", summary, "lead"));
  document.title = `${title} · NodeDir Documentation`;
  return h;
}
function section(route, title, requestedId = title, parent = $("article-body"), level = "h2", icon) {
  const root = requestedId.toLowerCase().replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "") || "section";
  let id = root;
  for (let i = 2; outlineEntries.has(id); i++) id = `${root}-${i}`;
  const block = make("section", "doc-section");
  const heading = make(level, "", title);
  if (icon !== undefined) heading.prepend(glyph("nodes", icon), " ");
  heading.id = `section-${id}`;
  heading.tabIndex = -1;
  block.append(heading);
  parent.append(block);
  const outlineTitle = level === "h3" ? `${parent.firstElementChild.textContent.trim()} — ${title}` : title;
  outlineEntries.set(id, { heading, link: link(routeHash(route.key, route.id, id), outlineTitle) });
  return block;
}
function renderOutline() {
  const outline = $("outline");
  outline.hidden = !outlineEntries.size;
  if (!outlineEntries.size) return;
  const list = make("ul");
  for (const { link: item } of outlineEntries.values()) {
    const li = make("li");
    li.append(item);
    list.append(li);
  }
  outline.append(make("p", "outline-title", "On this page"), list);
}
function lines(value) {
  if (Array.isArray(value)) return value.map(words).filter((text) => text.trim());
  return words(value).trim() ? [words(value)] : [];
}
function appendProse(container, value) {
  for (const line of lines(value)) container.append(prose("p", line));
}
function guideEntry(id) {
  return Object.hasOwn(guide, id) && record(guide[id]) ? guide[id] : {};
}
function textItems(value) {
  return Array.isArray(value) ? value.filter((text) => typeof text === "string" && text.trim()) : [];
}
function appendCallout(container, value, title) {
  const notes = textItems(value);
  if (!notes.length) return;
  const box = make("aside", "doc-notes");
  box.setAttribute("aria-label", title);
  box.append(make("h3", "", title));
  appendProse(box, notes);
  container.append(box);
}
function metadataRows(value) {
  if (Array.isArray(value)) return value.flatMap(metadataRows);
  if (typeof value === "string") return value.trim() ? [[value, ""]] : [];
  if (!record(value)) return value == null ? [] : [[words(value), ""]];
  if (Object.hasOwn(value, "name") || Object.hasOwn(value, "title") || Object.hasOwn(value, "label")) {
    return [[words(value.name ?? value.title ?? value.label ?? value.id) || "Field", value]];
  }
  return Object.entries(value);
}
function metadata(route, title, value, emptyText, parent, prefix, anchorTitle = title) {
  const block = parent ? section(route, title, `${prefix}-${anchorTitle}`, parent, "h3") : section(route, title);
  const rows = metadataRows(value);
  if (!rows.length) { block.append(make("p", "file-status", emptyText)); return; }
  const list = make("dl", "metadata");
  const displayed = new Set(["id", "name", "title", "label", "type", "kind", "dataType", "portType", "description", "summary"]);
  for (const [name, data] of rows) {
    const row = make("div", "metadata-row");
    const detail = make("dd");
    if (record(data)) {
      const type = words(data.type ?? data.kind ?? data.dataType ?? data.portType);
      if (type) detail.append(make("span", "field-type", type));
      appendProse(detail, data.description ?? data.summary);
      const extra = make("dl", "field-extra");
      for (const [key, prop] of Object.entries(data)) {
        if (displayed.has(key) || prop == null) continue;
        const field = make("div");
        field.append(make("dt", "", `${label(key)}:`), prose("dd", words(prop) || (prop === "" ? '""' : "—")));
        extra.append(field);
      }
      if (extra.childElementCount) detail.append(extra);
    } else appendProse(detail, data);
    if (!detail.childElementCount) detail.append(make("span", "file-status", "—"));
    row.append(make("dt", "", name), detail);
    list.append(row);
  }
  block.append(list);
}
function control(icon, title) {
  const el = make("button", "control");
  el.type = "button";
  el.append(glyph(icon), title);
  return el;
}
function liveMessage() {
  const el = make("p", "file-status");
  el.setAttribute("role", "status");
  return el;
}
function appendLegacyExample(block, item, steps) {
  if (record(item.example)) {
    const example = item.example;
    const intro = example.description ?? example.summary ?? example.overview;
    if (intro !== example.expectedOutput) appendProse(block, intro);
    for (const [key, value] of Object.entries(example)) {
      if (new Set(["description", "summary", "overview", "motionDescription", "alt"]).has(key) || value == null || value === "") continue;
      if (/^(url|href|file|available|hasExample)$/i.test(key) || typeof value === "boolean") continue;
      const p = make("p");
      p.append(make("strong", "", `${key === "composition" ? "Example graph" : label(key)}: `), prose("span", value));
      block.append(p);
    }
  } else if (typeof item.example === "string" && !item.example.endsWith(".ndir")) appendProse(block, item.example);
  if (steps.length) {
    block.append(make("h3", "", "Walkthrough"));
    const list = make("ol");
    for (const step of steps) list.append(prose("li", step));
    block.append(list);
  }
}
function exampleSection(block, item, legacySteps, motionId) {
  const entry = guideEntry(item.id);
  const steps = Array.isArray(entry.walkthrough) ? entry.walkthrough.filter((step) =>
    record(step) && typeof step.node === "string" && step.node.trim() && typeof step.text === "string" && step.text.trim()) : [];
  if (Array.isArray(entry.input) || Array.isArray(entry.output) || steps.length) {
    const io = make("div", "example-io");
    for (const [title, value] of [["Expected input", entry.input], ["Expected output", entry.output]]) {
      const items = textItems(value);
      if (!items.length) continue;
      const side = make("div");
      const list = make("ul");
      for (const text of items) list.append(prose("li", text));
      side.append(make("h3", "", title), list);
      io.append(side);
    }
    if (io.childElementCount) block.append(io);
    if (steps.length) {
      const list = make("ol", "example-walkthrough");
      for (const { node, text } of steps) {
        const step = make("li");
        step.append(make("strong", "", node), ": ", prose("span", text));
        list.append(step);
      }
      block.append(make("h3", "", "Walkthrough"), list);
    }
  } else {
    const steps = textItems(entry.walkthrough);
    appendLegacyExample(block, item, steps.length ? steps : legacySteps ?? []);
  }
  appendCallout(block, entry.important, "Important");
  appendCallout(block, entry.notes, "Notes");
  block.append(makeDemonstration(item, motionId));
}
function exampleFileName(item) {
  return `${item.id.replace(/[\\/:*?"<>|]/g, "_")}.ndir`;
}
function downloadExample(block, item) {
  const fileName = exampleFileName(item);
  const filePath = `/examples/${encodeURIComponent(item.id)}.ndir`;
  const controls = make("div", "example-controls");
  const download = control("download", "Download .ndir example");
  download.setAttribute("aria-label", `Download .ndir example: ${fileName}`);
  const message = liveMessage();
  download.addEventListener("click", async () => {
    if (download.hasAttribute("aria-disabled")) return;
    download.setAttribute("aria-disabled", "true");
    message.textContent = "Loading example file…";
    try {
      const response = await fetch(filePath, { method: "HEAD", redirect: "error", signal: pageResources.signal });
      if (!response.ok || response.headers.get("Content-Length") === "0" || response.headers.get("Content-Type")?.includes("text/html")) throw new Error("Unavailable");
      if (!download.isConnected) return;
      const a = link(filePath);
      a.download = fileName;
      a.hidden = true;
      block.append(a);
      a.click();
      a.remove();
      message.textContent = "Download requested. Check your browser’s downloads.";
    } catch { message.textContent = "Could not download the .ndir example. The file may not be bundled."; }
    finally { download.removeAttribute("aria-disabled"); }
  });
  controls.append(download, message);
  block.append(controls);
}
function makeDemonstration(item, motionId = item.id) {
  const panel = make("div", "demonstration");
  const description = words(item.example?.motionDescription).trim();
  appendProse(panel, description);
  const message = liveMessage();
  const figure = make("figure", "motion-frame");
  const reducedMotion = matchMedia("(prefers-reduced-motion: reduce)");
  const candidate = localAsset(item.example?.staticImage);
  const still = candidate && /\.(png|jpe?g)$/i.test(new URL(candidate).pathname) ? candidate : null;
  function renderMedia() {
    const reduced = reducedMotion.matches;
    figure.replaceChildren();
    figure.hidden = true;
    message.textContent = "";
    if (reduced && !still) {
      message.textContent = "Animation omitted for your reduced-motion preference. Read the written example above for the input, operation, and output.";
      return;
    }
    if (!motionId && !still) {
      message.textContent = "This example has no animation. See the written example above for the input, operation, and output.";
      return;
    }
    const image = make("img");
    image.loading = "lazy";
    image.alt = words(item.example?.alt) || `${item.title} example: input before the operation, the node’s action, and the resulting output.`;
    image.addEventListener("error", () => {
      if (image.parentElement !== figure) return;
      figure.hidden = true;
      message.textContent = "No illustration is available. See the written example above for the input, operation, and output.";
    }, { once: true });
    figure.append(image, make("figcaption", "", `${item.title} · Input, operation, and output in ${exampleFileName(item)}`));
    image.src = reduced || !motionId ? still : `/motion/${encodeURIComponent(motionId)}.gif`;
    figure.hidden = false;
  }
  reducedMotion.addEventListener("change", renderMedia, { signal: pageResources.signal });
  panel.append(message, figure);
  renderMedia();
  return panel;
}

function renderNode(route, item, group) {
  const entry = guideEntry(item.id);
  header(item.title, route.key, "", words(item.category), { ...group, icon: item.icon });
  downloadExample($("article-header"), item);
  if (item.description) $("article-header").append(prose("p", item.description, "lead"));
  const overview = section(route, "Overview");
  appendProse(overview, entry.overview || (!item.description ? "No overview is bundled for this node." : ""));
  appendProse(overview, entry.details);
  if (!overview.querySelector("p")) appendProse(overview, item.description);
  metadata(route, "Inputs", item.inputs, "This node has no listed inputs.");
  metadata(route, "Outputs", item.outputs, "This node has no listed outputs.");
  metadata(route, "Parameters", item.parameters, "This node has no listed parameters.");
  exampleSection(section(route, "Example", "example"), item);
}
function renderLoop(route, topic, group) {
  header(topic.title, route.key, topic.description, words(topic.category), { ...group, icon: topic.icon });
  appendProse(section(route, "Overview"), "In sets up the loop, Metadata describes the current trip, and Out returns the result. All three cards share one `loopId`. Wires, not card position, determine what belongs to the loop body.");
  const exampleLink = (anchor, text) => link(routeHash(route.key, route.id, anchor), text);
  for (const variant of topic.variants ?? []) {
    const block = section(route, variant.title, variant.role);
    appendProse(block, variant.description);
    block.append(exampleLink(variant.example, `See the ${variant.title.toLowerCase()} example`));
  }
  for (const component of topic.components) {
    const id = `${topic.id}-${component.role}`;
    const card = nodeCatalog.get(id);
    const entry = guideEntry(id);
    const block = section(route, `${topic.title} ${component.title}`, component.role, $("article-body"), "h2", card?.icon ?? topic.icon);
    appendProse(block, entry.overview || card?.description);
    appendProse(block, entry.details);
    const groupCard = topic.id === "for-each" ? nodeCatalog.get("for-each-group")?.components?.[component.role] : null;
    if (groupCard) appendProse(block, "The tables below distinguish **File** from **Group** mode.");
    for (const [name, key] of [["Inputs", "inputs"], ["Outputs", "outputs"], ["Parameters", "parameters"]]) {
      const empty = `This component has no listed ${key}.`;
      metadata(route, groupCard ? `${name} (File)` : name, card?.[key] ?? component[key], empty, block, component.role, name);
      if (groupCard) metadata(route, `${name} (Group)`, groupCard[key], empty, block, `${component.role}-group`, name);
    }
    const example = topic.examples.find(({ roles }) => roles.includes(component.role));
    block.append(exampleLink(example.role, `See the ${example.title.toLowerCase()}`));
  }
  for (const example of topic.examples) {
    const raw = nodeCatalog.get(example.source);
    const equivalent = example.source === "for-loop-in" ? topic : example.source === "for-each-in" ? nodeCatalog.get("for-each-file") : null;
    const data = raw?.example ?? equivalent?.example;
    // The file alias's composition describes a separate illustrative wiring, not this saved graph.
    const item = { example: equivalent?.id === "for-each-file" && !raw && record(data) ? { ...data, composition: null } : data,
      id: example.source, title: topic.title };
    const block = section(route, example.title, example.role);
    downloadExample(block, item);
    exampleSection(block, item, example.steps, example.motionId);
  }
}
function appendReferences(block, references) {
  if (!Array.isArray(references)) return;
  const caption = make("p", "source-caption", "Further reading: ");
  for (const reference of references) {
    if (!record(reference) || typeof reference.label !== "string" || !reference.label.trim() || typeof reference.url !== "string") continue;
    let url;
    try { url = new URL(reference.url); } catch { continue; }
    if (url.protocol !== "https:" || url.username || url.password) continue;
    if (caption.childElementCount) caption.append(", ");
    const resource = link(url.href, reference.label);
    resource.target = "_blank";
    resource.rel = "noopener noreferrer";
    caption.append(resource);
  }
  if (caption.childElementCount) block.append(caption);
}
function renderManual(route, item, group) {
  header(item.title, route.key, item.summary, "", { ...group, icon: item.icon });
  if (typeof item.download === "string" && item.download) {
    downloadExample($("article-header"), { id: item.download });
  }
  for (const entry of Array.isArray(item.sections) ? item.sections.filter(record) : []) {
    const block = section(route, words(entry.title) || "Details");
    const sources = textItems(entry.sources);
    if (sources.length) {
      const caption = make("p", "source-caption", "From: ");
      sources.forEach((path, index) => {
        if (index) caption.append(", ");
        caption.append(make("code", "", path));
      });
      block.append(caption);
    }
    appendProse(block, entry.paragraphs);
    if (typeof entry.code === "string" && entry.code.trim()) {
      const pre = make("pre");
      pre.tabIndex = 0;
      pre.append(make("code", "", entry.code));
      block.append(pre);
    }
    appendCallout(block, entry.important, "Important");
    appendCallout(block, entry.notes, "Notes");
    appendReferences(block, entry.references);
  }
  if (!outlineEntries.size) section(route, "Details").append(status("No further details are bundled for this topic."));
}
function directory(block, entries) {
  const list = make("ul", "section-list");
  for (const { key, id, title, description, icon } of entries) {
    const item = make("li");
    const a = link(routeHash(key, id));
    const copy = make("span", "list-copy");
    copy.append(make("strong", "", title));
    if (description) copy.append(prose("small", description));
    a.append(glyph(key, icon), copy);
    item.append(a);
    list.append(item);
  }
  block.append(list);
}
function renderHome() {
  header("Documentation", "home", "Look up node behavior, read the command-line reference, or understand how NodeDir evaluates a graph.");
  const block = section({ key: "home" }, "Browse the manual", "browse");
  directory(block, groups);
}
function renderGroup(route, group) {
  header(group.title, group.key, group.description);
  const block = section(route, "Topics");
  const items = topics.get(group.key);
  if (!items.length) block.append(status(sourceErrors.has(group.key === "nodes" ? "catalog" : "manual") ? "This section could not be loaded." : "No topics are bundled for this section."));
  else directory(block, items.map((item) => ({ ...item, key: group.key, description: item.description ?? item.summary })));
}
let pageResources = new AbortController();
function render(focus = false) {
  if (!loaded) return;
  const route = readRoute();
  const page = `${routeHash(route.key, route.id)}:${Boolean(route.invalid)}`;
  const changed = page !== renderedPage;
  if (changed) {
    pageResources.abort();
    pageResources = new AbortController();
    renderedPage = page;
    outlineEntries = new Map();
    for (const id of ["article-header", "article-body", "outline"]) $(id).replaceChildren();
    const group = groups.find((entry) => entry.key === route.key);
    const item = route.id && topics.get(route.key)?.find((entry) => entry.id === route.id);
    if (route.invalid || (!group && route.key !== "home") || (route.id && !item)) {
      header("Topic not found", "home", "This link does not match a bundled topic. Use the sidebar or return to the documentation home.");
      $("article-body").append(link("#home", "Back to documentation", "control"));
    } else if (route.key === "home") renderHome();
    else if (!item) renderGroup(route, group);
    else if (item.loop) renderLoop(route, item, group);
    else if (route.key === "nodes") renderNode(route, item, group);
    else renderManual(route, item, group);
    renderOutline();
  }
  updateCurrent(route);
  const target = outlineEntries.get(route.anchor)?.heading;
  if (target || changed && focus) {
    const heading = target || $("article-header").querySelector("h1");
    if (focus) heading.focus({ preventScroll: true });
    if (target) {
      const top = target.getBoundingClientRect().top + window.scrollY;
      window.scrollTo(0, Math.max(0, top - (mobile.matches ? 15 : $("toggle-topics").parentElement.offsetHeight + 16)));
    } else window.scrollTo(0, 0);
  }
}

function setTopicsOpen(open) {
  $("sidebar").classList.toggle("is-open", open);
  $("toggle-topics").setAttribute("aria-expanded", String(open));
}
$("toggle-topics").addEventListener("click", () => {
  const open = $("toggle-topics").getAttribute("aria-expanded") !== "true";
  setTopicsOpen(open);
  if (open) $("topic-search").focus();
});
$("sidebar").addEventListener("keydown", (event) => {
  if (event.key === "Escape" && mobile.matches && $("sidebar").classList.contains("is-open")) {
    event.preventDefault();
    setTopicsOpen(false);
    $("toggle-topics").focus();
  }
});
$("topic-search").addEventListener("input", () => { if (loaded) renderNav(); });
$("topic-search").addEventListener("keydown", (event) => {
  if (event.key !== "Enter") return;
  const topic = [...$("topic-nav").querySelectorAll("li a")].find((a) => !a.closest("[inert]") && a.getClientRects().length);
  if ($("topic-search").value.trim() && topic) { event.preventDefault(); topic.click(); }
});
document.querySelector(".skip-link").addEventListener("click", (event) => {
  event.preventDefault();
  $("content").focus();
});
document.addEventListener("click", (event) => {
  const a = event.target.closest('a[href^="#"]');
  if (!a || event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return;
  if (mobile.matches && (a.closest("#sidebar") || a.closest(".masthead"))) setTopicsOpen(false);
  if (a.hash === location.hash) {
    event.preventDefault();
    render(true);
    if (!readRoute().anchor) $("article-header").querySelector("h1")?.focus();
  }
});
window.addEventListener("hashchange", () => {
  const route = readRoute();
  if (groups.some(({ key }) => key === route.key)) {
    openGroup = route.key;
    if (!$("topic-search").value.trim()) setOpenGroup($("topic-nav"), openGroup);
  }
  render(true);
});

async function json(path) {
  if (location.protocol === "file:") throw new Error("Local host required");
  const response = await fetch(path, { redirect: "error", signal: AbortSignal.timeout(8000) });
  if (!response.ok) throw new Error(`HTTP ${response.status}`);
  return response.json();
}
function loadTheme() {
  if (location.protocol === "file:") return;
  const css = make("link");
  css.rel = "stylesheet";
  css.href = "/theme.css";
  css.addEventListener("error", () => {
    sourceErrors.set("theme", "Could not load the Desktop theme. Using the default colors.");
    showErrors();
  });
  document.head.append(css);
}
async function init() {
  loadTheme();
  const [catalogResult, guideResult, manualResult] = await Promise.allSettled([json("/catalog.json"), json("/nodes-guide.json"), json("/manual.json")]);
  if (guideResult.status === "fulfilled" && record(guideResult.value)) guide = guideResult.value;
  else sourceErrors.set("guide", "Could not load the node guide. Node metadata is still available if the catalog loaded.");
  if (catalogResult.status === "fulfilled" && Array.isArray(catalogResult.value?.nodes)) {
    configureNodeTopics(catalogResult.value.nodes);
    const version = catalogResult.value.version ?? catalogResult.value.appVersion ?? catalogResult.value.theme?.version;
    if ((typeof version === "string" || typeof version === "number") && words(version).trim()) {
      $("version").textContent = `version: ${words(version)}`;
      $("version").title = "NodeDir version";
      $("version").hidden = false;
    }
  } else sourceErrors.set("catalog", "Could not load the Core Nodes catalog.");
  if (manualResult.status === "fulfilled" && groups.slice(1).some(({ key }) => Array.isArray(manualResult.value?.[key]))) {
    for (const { key, title } of groups.slice(1)) {
      if (Array.isArray(manualResult.value[key])) topics.set(key, normalizedTopics(manualResult.value[key], key));
      else sourceErrors.set(key, `Could not load ${title} topics.`);
    }
  } else sourceErrors.set("manual", "Could not load the CLI, Syntax, and Program Internals manual.");
  if (location.protocol === "file:") sourceErrors.set("host", "Open Documentation from NodeDir to load the bundled files.");
  loaded = true;
  showErrors();
  openGroup = readRoute().key;
  renderNav();
  render();
  $("topic-nav").setAttribute("aria-busy", "false");
  $("article").setAttribute("aria-busy", "false");
}
init();
