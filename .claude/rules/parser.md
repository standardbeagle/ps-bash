---
paths:
  - "src/PsBash.Transpiler/Parser/**"
---

# PARSER. Ref: `docs/specs/parser-grammar.md`

文言：詞法多字符長先匹，IoNumber須緊鄰，<( >( 先於 < >，{a,b} 先於 LBrace；AST皆不可變record，CompoundWord不用裸字串。

## LEXER (BashLexer.cs)
- multi-char ops longest-first: `<<<` > `<<-` > `<<`.
- IoNumber reclass needs adjacency: only when `token.Position + token.Value.Length == redirectPos` (no gap).
- process-sub `<(` `>(` detected BEFORE single `<`/`>`.
- `{` / `}` are tokens only when they stand alone; glued to text (`{a,b}`, `{}`, `{}.bak`, `{fd}>f`) they are part of an ordinary word.
- a word ends only at a blank, a newline or an operator: two word tokens never touch (`BashParser.SplitWordAtCursor`, the word guard in `PsEmitter.WordGuard.cs`).

## PARSER (BashParser.cs)
- `ParseSimple` is core: collects words + redirects + heredocs + here-strings + env pairs in ONE loop.
- here-string `<<<` sets `hereDoc` directly (word = body); heredoc `<<` queues the delimiter in `pendingHeredocs`; post-loop `CollectHereDocBodies` slices each body from the `[BodyStart, BodyEnd)` span the LEXER stamped on the delimiter token (`BashLexer.SkipHeredocBodies`). Never re-derive the body from the token cursor.
- reserved words (`if then do done fi` …) break the word loop via `IsCompoundDelimiter`.
- NEW GRAMMAR pipeline: token kind → lexer → AST node → parser production → emitter case → tests at EACH layer.

## AST (Ast/*.cs)
- all nodes extend `BashNode`, immutable records.
- `CompoundWord` wraps `ImmutableArray<WordPart>`; never raw strings for parsed words.
- `Command.Simple.HereDocs` is `ImmutableArray<HereDoc>` (multiple `<<` + `<<<`); emitter uses the LAST for stdin.
