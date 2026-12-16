import argparse
import re
import subprocess
from pathlib import Path
from urllib.parse import unquote

ROOT = Path(__file__).resolve().parents[1]
LINK = re.compile(r'\[([^\]\n]*)\]\((<[^>]+>|(?:[^()\s]|\([^()\n]*\))*)(?:\s+"[^"]*")?\)')


def parse(path):
    anchors, links = set(), []
    fence = None
    for number, line in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
        if fence:
            if re.fullmatch(r" {0,3}" + fence[0] + "{" + str(len(fence)) + r",}\s*", line):
                fence = None
            continue
        marker = re.match(r" {0,3}(\x60{3,}|~{3,})", line)
        if marker:
            fence = marker[1]
            continue
        inline = r"\x60+([^\x60]+)\x60+"
        anchors.update(re.findall(r'<a\s+(?:name|id)="([^"]+)"', re.sub(inline, "", line)))
        line = re.sub(inline, lambda m: m[1].replace("[", ""), line)
        if re.match(r"^#{1,6}\s+", line):
            title = LINK.sub(r"\1", line.lstrip("#").strip())
            base = re.sub(r"[^\w -]", "", title.lower()).replace(" ", "-")
            anchor = base
            i = 0
            while anchor in anchors:
                i += 1
                anchor = f"{base}-{i}"
            anchors.add(anchor)
        for match in LINK.finditer(line):
            url = match[2].strip("<>")
            if not re.match(r"^(?:[a-zA-Z][\w+.-]*:|//)", url):
                links.append((number, url))
    return anchors, links


def destination(page, url):
    name = url.partition("#")[0].partition("?")[0]
    return (page.parent / unquote(name)).resolve() if name else page


def check(root):
    docs = root / "docs"
    pages = {p: parse(p) for p in docs.rglob("*.md")}
    edges = {p: set() for p in pages}
    errors = []
    for page, (_, links) in pages.items():
        for line, url in links:
            fragment = url.partition("#")[2]
            target = destination(page, url)
            if not target.is_relative_to(root) or not target.exists():
                errors.append(f"{page.relative_to(root)}:{line}: missing target {url}")
            elif target in pages:
                edges[page].add(target)
                if fragment and unquote(fragment) not in pages[target][0]:
                    errors.append(f"{page.relative_to(root)}:{line}: missing anchor {url}")
    seen = set()
    todo = [docs / "README.md"]
    if todo[0] not in pages:
        errors.append("Missing docs/README.md")
    while todo:
        page = todo.pop()
        if page not in seen:
            seen.add(page)
            todo.extend(edges.get(page, ()))
    errors.extend(f"Unreachable: {p.relative_to(root)}" for p in sorted(pages.keys() - seen))
    return errors, len(pages), sum(len(links) for _, links in pages.values())


def affected(root, files):
    for page in sorted((root / "docs").rglob("*.md")):
        _, links = parse(page)
        targets = [destination(page, url) for _, url in links if not url.startswith("#")]
        if any(f == page or any(f == t or t in f.parents for t in targets) for f in files):
            yield page.relative_to(root)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--affected", action="store_true", help="List pages linking to files changed since HEAD")
    args = parser.parse_args()
    if args.affected:
        files = set()
        for command in (["diff", "--name-only", "--no-renames", "-z", "HEAD"],
                        ["ls-files", "--others", "--exclude-standard", "-z"]):
            data = subprocess.check_output(["git", *command], cwd=ROOT)
            files.update(ROOT / name for name in data.decode().split("\0") if name)
        for page in affected(ROOT, files):
            print(page.as_posix())
        return
    errors, pages, links = check(ROOT)
    for error in errors:
        print(error)
    print(f"{pages} pages, {links} local links, {len(errors)} errors")
    raise SystemExit(bool(errors))


if __name__ == "__main__":
    main()
