CREATE TABLE chunks (
    id INTEGER PRIMARY KEY,
    doc_type TEXT NOT NULL,
    doc_title TEXT NOT NULL,
    section_title TEXT,
    breadcrumbs TEXT,
    source_path TEXT NOT NULL,
    anchor TEXT,
    help_id TEXT,
    content TEXT NOT NULL
);
CREATE TABLE kb_meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
CREATE TABLE api_symbols (
    symbol TEXT COLLATE NOCASE NOT NULL,
    chunk_id INTEGER NOT NULL REFERENCES chunks(id),
    PRIMARY KEY (symbol, chunk_id)
) WITHOUT ROWID;
CREATE VIRTUAL TABLE chunks_fts USING fts5(
    doc_type, doc_title, section_title, content,
    content='chunks', content_rowid='id'
);
