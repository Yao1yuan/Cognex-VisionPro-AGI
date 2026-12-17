import sqlite3
import argparse
import html
import tempfile
from collections import defaultdict
from contextlib import closing
from pathlib import Path
from bs4 import BeautifulSoup, NavigableString, Tag
import re
import multiprocessing

# -----------------------------
# DB 初始化
# -----------------------------
def init_db(db_path: Path):
    db_path.parent.mkdir(parents=True, exist_ok=True)
    with closing(sqlite3.connect(db_path)) as conn:
        conn.executescript(Path(__file__).with_name("schema.sql").read_text(encoding="utf-8"))


# -----------------------------
# Walkthrough 解析逻辑 (完整保真版)
# -----------------------------
NOISE_KEYS = ["Copyright", "All Rights Reserved", "Documentation built", "Send Feedback"]
TOC_KEY = "This topic contains the following sections"

def remove_scripts_styles(container: Tag):
    for sel in ["script", "style", "noscript"]:
        for t in container.select(sel):
            t.decompose()

def remove_footer_noise(container: Tag):
    for t in list(container.find_all(["p", "div", "span", "td"])):
        txt = t.get_text(" ", strip=True)
        if txt and any(k in txt for k in NOISE_KEYS):
            t.decompose()

def remove_walkthrough_toc(container: Tag):
    node = container.find(
        lambda t: isinstance(t, Tag) and t.get_text(" ", strip=True).startswith(TOC_KEY)
    )
    if not node: return
    to_delete = [node]
    sib = node.find_next_sibling()
    while sib:
        if isinstance(sib, Tag) and sib.find("div", class_="OH_regiontitle"):
            break
        text = sib.get_text(" ", strip=True) if isinstance(sib, Tag) else ""
        a_cnt = len(sib.find_all("a")) if isinstance(sib, Tag) else 0
        if a_cnt >= 3 and len(text) < 800:
            to_delete.append(sib)
            sib = sib.find_next_sibling()
            continue
        if a_cnt >= 8 and len(text) < 2000:
            to_delete.append(sib)
            sib = sib.find_next_sibling()
            continue
        break
    for t in to_delete:
        try: t.decompose()
        except: pass

def extract_text_blocks(element: Tag):
    # mainBody often has a plain <p> as a direct child. Searching only its
    # descendants drops exactly that paragraph and repeats nested table cells.
    for pre in element.select("div[id*='_code_Plain_']"):
        pre.decompose()
    for img in element.find_all("img"):
        alt_text = (img.get("alt") or "").strip()
        if alt_text:
            img.replace_with(f"[Image: {alt_text}]")
    text = element.get_text(" ", strip=True)
    return [text] if text else []

def get_doc_title(soup: BeautifulSoup, file_path: Path) -> str:
    doc_title_tag = soup.select_one("table.TitleTable td.OH_tdTitleColumn")
    if doc_title_tag:
        t = doc_title_tag.get_text(" ", strip=True)
        if t: return t
    h1 = soup.find("h1")
    if h1:
        t = h1.get_text(" ", strip=True)
        if t: return t
    return file_path.stem

def parse_walkthrough_html_worker(file_path_str: str, html_content=None):
    file_path = Path(file_path_str)
    soup = None
    try:
        if html_content is None:
            html_content = file_path.read_text(encoding="utf-8-sig")
        soup = BeautifulSoup(html_content, "lxml")

        main_body = soup.find("div", id=lambda x: x in ["mainBody", "content", "main", "topicContent", "body"])
        if not main_body:
            return []

        remove_scripts_styles(main_body)
        remove_walkthrough_toc(main_body)
        remove_footer_noise(main_body)

        doc_title = get_doc_title(soup, file_path)
        chunks = []
        section_title = "Introduction"
        anchor = ""
        content_acc = []

        def flush_chunk():
            nonlocal content_acc, section_title, anchor
            body = "\n".join([x for x in content_acc if x.strip()]).strip()
            if not body:
                content_acc = []
                return
            header = f"# {doc_title}\n## {section_title}\nDocType: walkthrough\nSource: {file_path.name}{('#' + anchor) if anchor else ''}\n"
            chunks.append({
                "doc_type": "walkthrough", "doc_title": doc_title, "section_title": section_title,
                "breadcrumbs": "", "source_path": str(file_path.resolve()), "anchor": anchor,
                "content": header + "\n" + body
            })
            content_acc = []

        for element in list(main_body.children):
            if isinstance(element, NavigableString):
                if element.strip():
                    content_acc.append(element.strip())
                continue
            if not isinstance(element, Tag): continue

            header_div = element.find("div", class_="OH_regiontitle")
            if header_div:
                flush_chunk()
                section_title = header_div.get_text(" ", strip=True) or "Section"
                anchor = ""
                prev_a = element.find_previous_sibling("a")
                if prev_a and prev_a.has_attr("id"): anchor = prev_a["id"]
                continue

            blocks = extract_text_blocks(element)
            if blocks: content_acc.extend(blocks)

        flush_chunk()
        return chunks
    except Exception as e:
        raise RuntimeError(f"Walkthrough parse error: {e}")
    finally:
        if soup: soup.decompose() # 必须手动释放，防止内存泄漏


# -----------------------------
# API 参考文档解析逻辑 (完整保真版)
# -----------------------------
NS_REG = re.compile(r"Namespace:\s*([A-Za-z0-9_.]+)")
DLL_REG = re.compile(r"\(in\s+([^)]+\.dll)\)\s*Version:\s*([0-9.]+)")

def parse_api_reference_html_worker(file_path_str: str, html_content=None):
    file_path = Path(file_path_str)
    soup = None
    try:
        if html_content is None:
            html_content = file_path.read_text(encoding="utf-8-sig")
        soup = BeautifulSoup(html_content, "lxml")
        
        footer = soup.find(id="OH_footer")
        if footer: footer.decompose()

        main = soup.find("div", id="mainBody")
        if not main: return None

        title_tag = soup.title or soup.select_one("table.TitleTable td.OH_tdTitleColumn")
        title = title_tag.get_text(" ", strip=True) if title_tag else file_path.stem

        summary_tag = main.select_one("div.summary")
        summary = summary_tag.get_text(" ", strip=True) if summary_tag else ""

        body_text = main.get_text("\n", strip=True)

        namespace = ""
        m = NS_REG.search(body_text)
        if m: namespace = m.group(1)

        assembly_name = ""
        asm_span = main.select_one('span[sdata="assembly"]')
        if asm_span: assembly_name = asm_span.get_text(" ", strip=True)

        dll = version = ""
        m = DLL_REG.search(body_text)
        if m: dll, version = m.group(1), m.group(2)

        syntax_pre = (soup.select_one("#snippetGroup_Syntax [id$='_code_Plain_Div1'] pre")
                      or soup.select_one("#snippetGroup_Syntax pre"))
        csharp = syntax_pre.get_text().strip().replace("\xa0", " ") if syntax_pre else ""

        details = []
        for param in main.select("#parameters dl"):
            name = param.find("dt")
            desc = param.find("dd")
            if name and desc:
                details.append(f"- {name.get_text(strip=True)}: {desc.get_text(' ', strip=True)}")
        for h in main.select("h4.subHeading"):
            heading = h.get_text(" ", strip=True)
            if heading.lower() not in {"return value", "property value"}:
                continue
            parts = []
            for item in h.next_siblings:
                if item.name in {"div", "h4"} or (item.name == "a" and item.get("name")):
                    break
                parts.append(str(item) if isinstance(item, NavigableString) else item.get_text(" ", strip=True))
            details.append(f"## {heading}\n{' '.join(parts).strip()}")

        remarks = []
        for region in main.select("div.OH_regiontitle"):
            if region.get_text(strip=True).lower() != "remarks":
                continue
            for item in region.parent.find_next_siblings():
                if "OH_CollapsibleAreaRegion" in item.get("class", []):
                    break
                text = item.get_text(" ", strip=True)
                if text:
                    remarks.append(text)

        exceptions = []
        exc_title = main.find(
            lambda t: isinstance(t, Tag) and t.name == "div"
            and "OH_regiontitle" in (t.get("class") or [])
            and t.get_text(" ", strip=True).lower() == "exceptions"
        )
        if exc_title:
            table = exc_title.find_next("table")
            if table:
                for r in table.find_all("tr")[1:]:
                    cols = r.find_all(["td", "th"])
                    if len(cols) >= 2:
                        exc = cols[0].get_text(" ", strip=True)
                        if exc: exceptions.append((exc, cols[1].get_text(" ", strip=True)))

        members_sections = []
        for region in main.select("div.OH_regiontitle"):
            section_name = region.get_text(" ", strip=True)
            if section_name not in {"Constructors", "Methods", "Fields", "Properties", "Events", "Members"}:
                continue
            tbl = region.find_next("table", class_="members")
            if not tbl: continue
            
            has_value = any("value" in th.get_text(" ", strip=True).lower() for th in tbl.find_all("th"))
            items = []
            for r in tbl.find_all("tr")[1:]: # 略过表头
                cols = r.find_all("td")
                if len(cols) < 2: continue
                name = cols[1].get_text(" ", strip=True)
                if not name: continue
                if has_value and len(cols) >= 4:
                    items.append((f"{name} = {cols[2].get_text(' ', strip=True)}", cols[3].get_text(" ", strip=True)))
                else:
                    items.append((name, cols[2].get_text(" ", strip=True) if len(cols) >= 3 else ""))
            
            if items: members_sections.append((section_name, items))

        # 构建纯文本存储结构
        lines = [f"# {title}", "DocType: api"]
        if summary: lines.append(f"Summary: {summary}")
        if namespace: lines.append(f"Namespace: {namespace}")
        
        parts = [x for x in [assembly_name, f"({dll})" if dll else "", f"Version: {version}" if version else ""] if x]
        if parts: lines.append("Assembly: " + " ".join(parts))

        if csharp: lines += ["", "## Syntax (C#)", csharp]
        if details: lines += ["", "## Parameters and values", *details]
        if remarks: lines += ["", "## Remarks", *remarks]
        if exceptions:
            lines += ["", "## Exceptions"] + [f"- {e}: {c}" for e, c in exceptions]
        
        if members_sections:
            lines += ["", "## Members"]
            for sec_name, items in members_sections:
                lines.append(f"### {sec_name}")
                # 无截断！提取该类的所有 API 成员
                for name, desc in items:
                    lines.append(f"- **{name}**: {desc}" if desc else f"- **{name}**")

        see_also = [a.get_text(" ", strip=True) for a in soup.select("div.seeAlsoStyle a")]
        if see_also: lines += ["", "## See Also"] + [f"- {x}" for x in see_also]

        lines += ["", f"Source: {file_path.name}"]

        return {
            "doc_type": "api", "doc_title": title, "section_title": "API Reference",
            "breadcrumbs": namespace, "source_path": str(file_path.resolve()),
            "anchor": "", "content": "\n".join(lines).strip(),
            "enum_ids": [cell["target"] for cell in main.select('#memberList td[target^="F:"]')
                         if cell.select_one(".selflink")]
        }
    except Exception as e:
        raise RuntimeError(f"API parse error: {e}")
    finally:
        if soup: soup.decompose() # 必须手动释放，防止内存泄漏


META = re.compile(r'<meta\s+name="([^"]+)"\s+content="([^"]*)"', re.I)
VERSION = re.compile(r'OH_tdRunningTitleColumn[^>]*>\s*Cognex VisionPro\s+([\d.]+)', re.I)
SITEMAP = re.compile(r'<(/?ul)\b|<param\s+name="(Name|Local)"\s+value="([^"]*)"', re.I)


def sitemap(index):
    """Stream the large HTML Help indexes; each UL is a level in the tree."""
    stack = []
    with index.open(encoding="utf-8-sig") as source:
        for line in source:
            for match in SITEMAP.finditer(line):
                tag, name, value = match.groups()
                if tag:
                    if tag.lower() == "ul":
                        stack.append("")
                    elif stack:
                        stack.pop()
                elif name.lower() == "name" and stack:
                    stack[-1] = html.unescape(value).strip()
                elif stack:
                    filename = Path(value.split("#")[0]).name.casefold()
                    yield filename, tuple(stack)


def symbol_keys(help_id, keywords):
    if not re.match(r"^[TNMPFE]:", help_id):
        return set()
    qualified = help_id[2:]
    base = qualified.split("(", 1)[0]
    parts = base.split(".")
    short = parts[-1] if help_id[0] in "TN" else ".".join(parts[-2:])
    keys = {help_id, qualified, base, short, short + qualified[len(base):]}
    for keyword in keywords:
        name = keyword.split(" ", 1)[0]
        if name and base.casefold().endswith("." + name.casefold()):
            keys.add(name)
    return keys


def parse_document(job):
    file_path, forced = job
    raw = file_path.read_text(encoding="utf-8-sig")
    header = raw.split("</head>", 1)[0]
    metadata = {key.lower(): html.unescape(value) for key, value in META.findall(header)}
    help_id = metadata.get("microsoft.help.id", "")
    content_type = metadata.get("microsoft.help.contenttype", "").lower()
    version = VERSION.search(raw)
    if forced:
        kind = forced
    elif content_type == "reference" or re.match(r"^(?:[TNMPFE]:|Overload:)", help_id):
        kind = "api"
    elif content_type:
        kind = "walkthrough"
    else:
        return file_path, help_id, None, []
    if kind == "api":
        row = parse_api_reference_html_worker(str(file_path), raw)
        rows = [row] if row else []
    else:
        rows = parse_walkthrough_html_worker(str(file_path), raw)
    return file_path, help_id, version.group(1) if version else None, rows


def build_index(destination, sources, workers=1):
    toc = {}
    keywords = defaultdict(set)
    jobs = []
    for root, forced in sources:
        if not root.is_dir():
            raise FileNotFoundError(root)
        if not forced:
            for index in root.glob("*.hhc"):
                for file, path in sitemap(index):
                    toc[file] = " > ".join(path[:-1])
            for index in root.glob("*.hhk"):
                for file, path in sitemap(index):
                    keywords[file].add(path[-1])
        jobs.extend((file, forced) for file in sorted(root.rglob("*.htm*")) if file.is_file())
    if not jobs:
        raise ValueError("No help pages found.")

    destination.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=destination.parent) as staging:
        db = Path(staging) / destination.name
        init_db(db)
        conn = sqlite3.connect(db)
        try:
            versions = set()
            skipped = 0
            with multiprocessing.Pool(processes=workers, maxtasksperchild=50) as pool:
                for file, help_id, version, rows in pool.imap(parse_document, jobs, chunksize=16):
                    if version:
                        versions.add(version)
                    key = file.name.casefold()
                    if not rows:
                        skipped += 1
                        print(f"No indexable content: {file.name}")
                    for row in rows:
                        row["help_id"] = help_id
                        row["breadcrumbs"] = toc.get(key) or row["breadcrumbs"]
                        enum_ids = row.pop("enum_ids", [])
                        cursor = conn.execute("""
                            INSERT INTO chunks (doc_type, doc_title, section_title, breadcrumbs,
                                                source_path, anchor, content, help_id)
                            VALUES (:doc_type, :doc_title, :section_title, :breadcrumbs,
                                    :source_path, :anchor, :content, :help_id)
                        """, row)
                        if row["doc_type"] == "api":
                            keys = symbol_keys(help_id, keywords[key])
                            for member in enum_ids:
                                keys.update(symbol_keys(member, keywords[key]))
                            conn.executemany("INSERT OR IGNORE INTO api_symbols VALUES (?, ?)",
                                             [(name, cursor.lastrowid) for name in sorted(keys)])
            if len(versions) > 1:
                raise ValueError(f"Do not mix different VisionPro releases: {sorted(versions)}")
            if versions:
                conn.execute("INSERT INTO kb_meta VALUES ('documentation_version', ?)", (versions.pop(),))
            count = conn.execute("SELECT count(*) FROM chunks").fetchone()[0]
            if not count:
                raise ValueError("No documents indexed; keeping the previous database.")
            conn.execute("INSERT INTO chunks_fts(chunks_fts) VALUES('rebuild')")
            conn.execute("INSERT INTO chunks_fts(chunks_fts) VALUES('optimize')")
            conn.commit()
        finally:
            conn.close()
        db.replace(destination)
    print(f"Indexed {count} chunks from {len(jobs)} pages; skipped {skipped}. Output: {destination}")


def main():
    parser = argparse.ArgumentParser(description="Build a versioned VisionPro offline index.")
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--docs_dir", type=Path, help="Mixed VisionPro.Documentation directory with HHC, HHK and HTML")
    source.add_argument("--walk_dir", type=Path, help="Legacy, pre-separated walkthroughs")
    parser.add_argument("--api_dir", type=Path, help="Legacy, pre-separated API pages")
    parser.add_argument("--db_path", type=Path, default=Path("visionpro_all.db"))
    args = parser.parse_args()
    if args.docs_dir and args.api_dir:
        parser.error("--api_dir requires --walk_dir")
    sources = [(args.docs_dir, None)] if args.docs_dir else [(args.walk_dir, "walkthrough")]
    if args.api_dir:
        sources.append((args.api_dir, "api"))
    build_index(args.db_path, sources, max(1, multiprocessing.cpu_count() - 1))

if __name__ == "__main__":
    multiprocessing.freeze_support()
    main()
