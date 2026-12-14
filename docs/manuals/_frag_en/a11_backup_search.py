"""English user guide fragment: backup and profile transfer,
search across meetings/memory/settings, questions to PDF pages and
the AI meeting summary."""


def chapters(h):
    return [
        ("Search across meetings and memory", "".join([
            h.p("Since version 2.32.0, search unifies meeting history and Buddy Memory. "
                "A query runs against two indexes at once: the exact text index "
                "(words as written) and the semantic E5-embedding index (the same "
                "question in different words). Results are ranked together, so both "
                "the exact phrase and a paraphrase are found."),

            h.h2("Where to search"),
            h.ul([
                "<b>“Ask memory”</b> (the memory window) — a source selector on top: "
                "“Memory and meetings” (default), “Memory only”, “Meetings only”. "
                "The answer contains the found facts, the meeting date and a "
                "clickable source.",
                "<b>The left search field in meeting history</b> — results across "
                "all saved meetings, without a “last N” limit. Clicking a result "
                "opens the meeting and highlights the matching utterance with a "
                "golden background (visible in both themes).",
                "<b>Search inside an open transcript</b> — Ctrl+F in the meeting "
                "window: a search field, a “2 of 7” counter, Enter for the next "
                "match, Shift+Enter for the previous one. If the match is inside "
                "the AI summary, jumping there marks the source.",
            ]),

            h.img("43-search-meetings.png",
                  "Searching meeting history: a query and the matched utterances",
                  "wide"),

            h.h2("What an answer shows"),
            h.p("Each result is labeled by type: participant words, an AI answer or "
                "an AI summary. An AI answer from a past chat is not passed off as "
                "a participant's words — the label makes that clear. Clicking the "
                "source opens the history on the exact utterance."),
            h.p("If the semantic index is still building (first launch or a large "
                "update), exact search works right away and the status shows the "
                "incomplete readiness. On a timeout the app honestly reports "
                "“search did not finish — retry” instead of returning an empty answer."),
        ])),

        ("Backup and transfer", "".join([
            h.p("The “Backup and transfer” settings section packs the whole "
                "profile into a single password-protected archive and unpacks it "
                "on another computer or into a clean profile."),
            h.img("38-tab-backup.png",
                  "The Backup section in settings: an archive under a password",
                  "wide"),

            h.h2("What goes into the archive"),
            h.ul([
                "memory (facts, decisions, tasks) and its change history;",
                "meetings, transcripts and AI summaries with source links;",
                "attachments and images with the original files;",
                "settings, custom prompts and LLM profiles;",
                "saved secrets — in a transferable form (see the password note below).",
            ]),
            h.p("Before the archive is created, an inventory of the stores and a "
                "size estimate is shown. Downloaded models are NOT included by "
                "default: the “Exclude downloaded models” checkbox is on, and at "
                "the new location the models are downloaded again. For a full "
                "transfer including models, clear that checkbox (that is "
                "gigabytes). User data cannot be excluded. Archives created "
                "before this setting existed restore in full, models directory "
                "included."),

            h.h2("Creating a backup"),
            h.p("“Create backup” → choose a file → set a password. The password is "
                "needed specifically for the secrets: API keys are packed so they "
                "open on another computer without depending on the old Windows "
                "account (the old PC's DPAPI is not required). The database "
                "snapshot is taken consistently — a running SQLite with WAL is "
                "copied correctly. During packing you see progress and a stop "
                "button."),

            h.h2("Restoring"),
            h.p("“Restore from archive” → file → password. The format, version "
                "and integrity are checked first; the archive contents are shown "
                "with a warning that the current profile will be replaced. Data "
                "about to be replaced is backed up itself; the restore runs in a "
                "temporary directory and is applied consistently — on an error "
                "or a wrong password the original profile stays untouched. An "
                "archive cannot write files outside the restore directory."),
            h.p("Paths inside the profile are remapped to the new location. "
                "External files missing on the new PC (MCP tool executables, "
                "model directories, the save folder) appear in the report as "
                "“Missing” without canceling the rest of the restore. After it "
                "finishes you see the same meetings, facts, documents and "
                "settings; source links work, and the meeting search index "
                "rebuilds automatically on the first search — the status shows "
                "it while it builds."),
        ])),

        ("Documents: questions to pages and the whole PDF", "".join([
            h.p("A PDF attached to a meeting now answers both pinpoint and "
                "general questions. The document status shows a page breakdown: "
                "“Ready: 350/350 pp. · OCR: 2 pp.” — how many pages in total, "
                "how many were read through the text layer, how many went "
                "through OCR and how many produced nothing (with their numbers)."),

            h.h2("A question about a page"),
            h.p("“What does page 87 say?” — the number is treated as a PDF page "
                "address (1-based numbering), not as a word to search for. "
                "Ranges are supported (“pp. 5-8”, “3 through 6”, “pages 2–4”) "
                "and the document tail (“the last 3 pages”, “end of the "
                "document”). If the book's printed numbering differs from the "
                "PDF pages, the PDF number is used — the answer notes this."),

            h.h2("A question about the whole document"),
            h.p("A general question (“what is this document about”) starts a "
                "staged summarization of the entire PDF: the document is read "
                "in parts with progress and a stop button. This is not a "
                "“sample the beginning, middle and end” trick — the summary "
                "covers the whole file. Fragments for the request are chosen "
                "to fit the model's context with reserve for the answer, so "
                "large documents do not hit the limit."),

            h.h2("Tip"),
            h.p("When several documents are attached, name the one you mean in "
                "the question (“in the supply contract…”) — otherwise the "
                "assistant asks which document you mean."),
        ])),

        ("Search in settings", "".join([
            h.p("The search bar at the top of the settings window searches "
                "parameter names, sections and descriptions — including "
                "synonyms: “llm”, “model”, “tokens”, “ocr”, “memory”, “backup”. "
                "API key values and other secrets are never indexed."),
            h.img("41-settings-search.png",
                  "Settings search: matches across parameter names and sections",
                  "wide"),
            h.p("Clicking a result opens the right section, scrolls to the "
                "parameter and briefly highlights it. Search itself changes "
                "nothing: edits you already typed are kept when you close the "
                "search. If nothing matches, a “Nothing found” state is shown."),
            h.p("The assistant can add a link to a specific setting in its "
                "answer. The link opens the right tab, scrolls to the field and "
                "highlights the field itself, not the whole section. This helps "
                "you reach allowed folders, tool limits and the answer-length "
                "limit. Following the link does not change the setting's value."),
        ])),

        ("AI meeting summary", "".join([
            h.p("The “AI meeting summary” button builds the result from parts of "
                "the transcript: the current stage and progress are visible, and "
                "it can be stopped. Reasoning models get a budget reserved for "
                "reasoning, so the answer does not stop mid-thought and does not "
                "show raw reasoning instead of the result."),
            h.img("42b-meeting-summary.png",
                  "AI meeting summary: the result assembled below the transcript",
                  "wide"),
            h.p("On an error or a cancel, the parts already finished are kept "
                "and only the unfinished ones are retried — a previous summary "
                "is not erased. The result is bound to the meeting: switching "
                "windows and restarting the app do not lose it."),
        ])),
    ]
