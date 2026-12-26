#!/usr/bin/env python3
"""Auditor léxico reproduzível de escala para o repositório strata-sql."""

from __future__ import annotations

import argparse
import csv
import hashlib
import io
import os
import sys
import tokenize
from dataclasses import dataclass
from pathlib import Path

MIN_LINES_PER_FILE = 101
MIN_TOTAL_FILES = 1001
MIN_TOTAL_LINES = 101101

IGNORED_DIRS = {
    ".git", ".vs", ".vscode", ".idea", "bin", "obj", "TestResults",
    "__pycache__", ".pytest_cache", "node_modules", "packages", "dist", "build",
}

EXCLUDED_EXTENSIONS = {
    ".md", ".txt", ".csv", ".json", ".sln", ".csproj", ".xml", ".yaml", ".yml",
    ".toml", ".strata", ".wal", ".idx", ".bak", ".png", ".svg", ".ico",
}


@dataclass(frozen=True)
class AuditEntry:
    path: str
    category: str
    effective_lines: int
    exclusion_reason: str
    content_hash: str


def count_effective_cs_lines(text: str) -> tuple[int, str]:
    effective = 0
    normalized_tokens: list[str] = []
    in_block_comment = False

    for raw_line in text.splitlines():
        i = 0
        n = len(raw_line)
        line_has_code = False
        line_parts: list[str] = []
        in_string = False
        string_char = '"'

        while i < n:
            ch = raw_line[i]
            nxt = raw_line[i + 1] if i + 1 < n else ""
            if in_block_comment:
                if ch == "*" and nxt == "/":
                    in_block_comment = False
                    i += 2
                else:
                    i += 1
                continue
            if in_string:
                line_parts.append(ch)
                if ch == "\\" and i + 1 < n:
                    line_parts.append(raw_line[i + 1])
                    i += 2
                    continue
                if ch == string_char:
                    in_string = False
                i += 1
                continue
            if ch == "/" and nxt == "/":
                break
            if ch == "/" and nxt == "*":
                in_block_comment = True
                i += 2
                continue
            if ch in ('"', "'"):
                in_string = True
                string_char = ch
                line_has_code = True
                line_parts.append(ch)
                i += 1
                continue
            if not ch.isspace():
                line_has_code = True
                line_parts.append(ch)
            i += 1

        if line_has_code:
            effective += 1
            normalized_tokens.append("".join(line_parts))

    digest = hashlib.sha256("\n".join(normalized_tokens).encode("utf-8")).hexdigest()
    return effective, digest


def count_effective_py_lines(text: str) -> tuple[int, str]:
    code_lines: set[int] = set()
    normalized: list[str] = []
    try:
        tokens = tokenize.generate_tokens(io.StringIO(text).readline)
        for tok in tokens:
            if tok.type in (tokenize.NL, tokenize.NEWLINE, tokenize.INDENT, tokenize.DEDENT, tokenize.COMMENT, tokenize.ENDMARKER):
                continue
            if tok.type == tokenize.STRING and tok.start[1] == 0:
                continue
            code_lines.add(tok.start[0])
            normalized.append(tok.string)
    except tokenize.TokenError:
        for line in text.splitlines():
            s = line.strip()
            if s and not s.startswith("#"):
                code_lines.add(len(code_lines) + 1)
                normalized.append(s)
    digest = hashlib.sha256(" ".join(normalized).encode("utf-8")).hexdigest()
    return len(code_lines), digest


def classify_file(rel_posix: str) -> tuple[str, str]:
    suffix = Path(rel_posix).suffix.lower()
    if suffix in EXCLUDED_EXTENSIONS:
        return "excluido", f"extensao_nao_codigo:{suffix}"
    if rel_posix.startswith("src/") and suffix == ".cs":
        return "producao", ""
    if rel_posix.startswith("tests/") and suffix == ".cs":
        return "teste", ""
    if rel_posix.startswith("scripts/") and suffix in (".py", ".ps1"):
        return "script", ""
    return "sem_classificacao", f"caminho_ou_extensao_nao_mapeada:{suffix}"


def run_audit(root: Path, strict: bool) -> int:
    entries: list[AuditEntry] = []
    hash_groups: dict[str, list[str]] = {}
    below_min: list[tuple[str, int]] = []
    unclassified: list[str] = []

    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = sorted(d for d in dirnames if d not in IGNORED_DIRS)
        for fname in sorted(filenames):
            full = Path(dirpath) / fname
            rel = full.relative_to(root).as_posix()
            cat, reason = classify_file(rel)
            if cat == "excluido":
                entries.append(AuditEntry(rel, cat, 0, reason, ""))
                continue
            if cat == "sem_classificacao":
                unclassified.append(rel)
                entries.append(AuditEntry(rel, cat, 0, reason, ""))
                continue

            text = full.read_text(encoding="utf-8", errors="replace")
            if full.suffix.lower() == ".py":
                lines, digest = count_effective_py_lines(text)
            else:
                lines, digest = count_effective_cs_lines(text)

            entries.append(AuditEntry(rel, cat, lines, "", digest))
            hash_groups.setdefault(digest, []).append(rel)
            if lines < MIN_LINES_PER_FILE:
                below_min.append((rel, lines))

    csv_path = root / "INVENTARIO_ARQUIVOS.csv"
    with csv_path.open("w", newline="", encoding="utf-8") as f:
        writer = csv.writer(f)
        writer.writerow(["caminho", "categoria", "linhas_efetivas", "motivo_exclusao", "hash"])
        for e in entries:
            writer.writerow([e.path, e.category, e.effective_lines, e.exclusion_reason, e.content_hash])

    prod = [e for e in entries if e.category == "producao"]
    tests = [e for e in entries if e.category == "teste"]
    scripts = [e for e in entries if e.category == "script"]
    dups = [paths for paths in hash_groups.values() if len(paths) > 1]
    total_files = len(prod) + len(tests) + len(scripts)
    total_lines = sum(e.effective_lines for e in prod + tests + scripts)

    print(f"Producao : {len(prod)} arquivos, {sum(e.effective_lines for e in prod)} linhas efetivas")
    print(f"Testes   : {len(tests)} arquivos, {sum(e.effective_lines for e in tests)} linhas efetivas")
    print(f"Scripts  : {len(scripts)} arquivos, {sum(e.effective_lines for e in scripts)} linhas efetivas")
    print(f"Total    : {total_files} arquivos proprios, {total_lines} linhas efetivas")
    print(f"Duplicatas: {len(dups)} grupos | Abaixo de {MIN_LINES_PER_FILE} linhas: {len(below_min)} | Sem classificacao: {len(unclassified)}")

    if below_min:
        print(f"ERRO: Arquivos abaixo do minimo individual: {below_min}")
        return 1
    if dups or unclassified:
        print("ERRO: Duplicatas ou arquivos sem classificacao detectados.")
        return 1
    if strict and (total_files < MIN_TOTAL_FILES or total_lines < MIN_TOTAL_LINES):
        print(f"ERRO ESTRITO: Meta de escala nao atingida ({total_files}/{MIN_TOTAL_FILES} arquivos, {total_lines}/{MIN_TOTAL_LINES} linhas).")
        return 1
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Auditor de código strata-sql")
    parser.add_argument("--estrito", action="store_true", help="Falha se não atingir 1.001 arquivos / 101.101 linhas.")
    args = parser.parse_args()
    return run_audit(Path.cwd(), args.estrito)


if __name__ == "__main__":
    sys.exit(main())
