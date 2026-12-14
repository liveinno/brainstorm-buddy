"""English user guide fragment: Buddy Memory — the “Memory” settings tab,
the Memory Center, “Ask memory”, the pre-meeting brief and the
post-meeting review window."""


def chapters(h):
    return [
        ("Memory (Buddy Memory)", "".join([
            h.p("Buddy Memory is the long-term memory of your meetings: the app "
                "remembers decisions, tasks, deadlines and facts from "
                "conversations and feeds them into the context of future calls. "
                "After a few meetings the assistant already “remembers” what was "
                "agreed last week and does not ask you again."),
            h.p("Since version 2.16.0 memory is on by default: the “Meeting "
                "memory” checkbox and both sub-checkboxes (read and write) are "
                "set right after installation. You can turn it off at any time "
                "on the “Memory” tab in settings — already saved data is not "
                "deleted. All data lives locally in a single SQLite file — "
                "%APPDATA%\\BrainstormBuddy\\memory.db — searched through an "
                "FTS5 full-text index (if the SQLite build ever lacks it, a "
                "plain LIKE search kicks in). No cloud is used: the only thing "
                "that leaves the machine is the fact-extraction prompt text, "
                "and only when memory extraction is set to use an LLM."),

            h.p("Extraction from meeting history runs in the background. While "
                "the model processes a meeting you can read history, minimize "
                "its window and work with settings. Saved records are "
                "searchable right away; there is no need to wait for the "
                "background embedding pass to finish."),
            h.p("Records are distributed across scopes and linked to people. "
                "The people list grows automatically, including from facts "
                "written by the main chat and the voice assistant. The record "
                "type reflects the content: a fact, a decision, a task, an idea "
                "or an open question. The status shows the record's state, for "
                "example whether it is active or already done."),
            h.p("In a space thread the assistant gets that space's memory, "
                "including records of linked meetings. Space isolation is kept: "
                "selecting a thread does not grant access to the memory of "
                "another isolated space."),

            h.h2("Turning it on and off"),
            h.p("Settings → “Memory” tab → the “Meeting memory (Buddy Memory)” "
                "checkbox. Next to it are two independent checkboxes: “Read "
                "memory during a call” (found facts are mixed into the LLM "
                "answer context) and “Remember this meeting” (facts are "
                "extracted from the transcript after the meeting). They can be "
                "enabled separately — for example, read memory without writing "
                "anything new."),
            h.p("Once enabled, statistics appear at the bottom of the tab "
                "(“N facts · M meetings · …”), and the tray-icon menu gains a "
                "“Memory” item that opens the memory center. The service comes "
                "up as soon as you press “Save” — no app restart needed."),
            h.img("32-tab-memory.png",
                  "The “Memory” tab in settings: the “Meeting memory "
                  "(Buddy Memory)” checkbox and save modes",
                  "wide"),

            h.h2("Save mode"),
            h.p("The “Save mode” field decides how deeply a meeting turns into "
                "memory:"),
            h.table(
                ["Value", "What is saved after a meeting"],
                [
                    ["Off", "Nothing. The meeting is written to the journal as "
                     "usual but does not reach memory."],
                    ["Summary only", "Only the final meeting summary — "
                     "individual facts are not extracted."],
                    ["Smart memory (facts + summary)", "The LLM parses the "
                     "transcript and stores individual facts: decisions, tasks, "
                     "deadlines, open questions — plus the summary. The main "
                     "working mode."],
                    ["Full archive", "Everything is saved, including the "
                     "detailed transcript binding of facts to utterances. More "
                     "data for “Show source”, but memory.db grows faster."],
                ]),

            h.h2("Extraction review"),
            h.p("The “Extraction review” field decides whether fresh facts enter "
                "memory immediately or through your eyes:"),
            h.table(
                ["Value", "How it works"],
                [
                    ["Automatic", "Extracted facts become active immediately "
                     "and take part in recall on the next meetings."],
                    ["Review before saving", "After the meeting the "
                     "“Post-meeting memory review” window opens with the "
                     "extracted list and checkboxes. “Save selected”, “Save "
                     "all” or “Reject all”. If you simply leave the window "
                     "alone it closes itself after 30 seconds and saves the "
                     "selected items; Esc or the close button exits without "
                     "writing (the facts stay in the “Pending” state)."],
                    ["Manual only", "Facts are extracted but stay in the "
                     "“Pending” state — you confirm them yourself in the "
                     "memory center when convenient."],
                ]),
            h.callout("info", "A tip for starting out",
                      "Set “Review before saving” for the first weeks: you will "
                      "see exactly what the app considers a fact, and nothing "
                      "extra leaks into the context of future answers."),

            h.h2("Memory model and embeddings"),
            h.ul([
                "“Memory model”: “Same as the assistant” (the main provider), "
                "“Separate model” (its own provider and model for extraction) "
                "or “Off” — fact extraction does not run; memory is available "
                "read-only and for manual entry.",
                "“Embeddings”: “Off” (full-text search only), “Local "
                "(multilingual)” (the E5 model computes on the machine, "
                "semantic search with no network) or “OpenAI-compatible API” "
                "(an external service computes the vectors). Switching the "
                "mode starts a background reindex — visible on the “Tasks” tab "
                "of the memory center.",
                "“Automatic recall” mixes found facts into LLM answers; next "
                "to it are the “Max memory tokens in context” and “Max facts "
                "in context” caps. The search is time-boxed and does not delay "
                "the answer.",
            ]),

            h.h2("Searching past meetings"),
            h.p("The “Search past meetings for answers” checkbox enables mixing "
                "fragments of past meeting journals into the answer context. "
                "Unchecked means answers do not use meeting history. The "
                "“Meeting search timeout” slider sets how long to wait for "
                "search (500–10,000 ms, default 1500 ms) before answering "
                "without it. If the timeout fires, exact word matches are "
                "kept — only the semantic results may be missing; the answer "
                "is marked as incomplete."),

            h.p("Local mode uses the intfloat/multilingual-e5-small model (MIT "
                "license, ONNX, CPU only): ~470 MB of weights (FP32). In the "
                "full (Full) installation the model already sits in the "
                "program directory under models\\e5 — semantic recall works "
                "right away with no network; if the model files are absent, "
                "the weights are downloaded once via the button on the tab "
                "into %APPDATA%\\BrainstormBuddy\\models\\e5. The model loads "
                "lazily — it enters memory on the first semantic request, not "
                "at app start, and unloads after an idle period. On CPUs with "
                "AVX-512 VNNI the download automatically picks the quantized "
                "INT8 build (~113 MB). Since 2.16.0 memory is on by default — "
                "it can be switched off with the checkbox on this same tab."),

            h.h2("Memory on the assistant's request"),
            h.p("If you ask the assistant “remember that…” (or “forget …”, "
                "“correct in memory …”) during a meeting, the model prepends a "
                "hidden directive [[MEMORY_ADD]] / [[MEMORY_UPDATE]] / "
                "[[MEMORY_FORGET]] to its answer. The app parses it, writes to "
                "memory immediately and shows a green toast (5 seconds) with "
                "what exactly was saved. The directives themselves are never "
                "shown to you — not in the answer bubble, not in the karaoke "
                "feed, not in the journal. Writing only works when “Remember "
                "this meeting” is on for the meeting (the green memory chip)."),

            h.h2("Extracting facts from a transcription file"),
            h.p("In the “File transcription” window, a finished result has a "
                "“🧠 Extract to memory” button: a dialog opens where you can "
                "set your own extraction rules (“agreements and deadlines "
                "only” and so on — the field can be remembered), then the LLM "
                "parses the transcript and shows the found facts with "
                "checkboxes — only the checked ones are saved. With memory "
                "off, the dialog honestly says so and does nothing."),
            h.p("Extraction from meeting history works in a separate "
                "non-modal window. While the model processes the text you can "
                "minimize the history, read other meetings and use settings."),
            h.p("Memory records differ by type: fact, decision, action, idea, "
                "open question and others. Type and status describe the "
                "record's meaning, not how it was added. This applies to "
                "extraction from a meeting, the main chat and the voice "
                "assistant."),


            h.h2("The Memory Center"),
            h.p("The separate “Memory — Memory Center” window opens from the "
                "tray-icon menu → “Memory” or via the “Memory center” button "
                "on the “Memory” settings tab. It is the control panel for all "
                "accumulated memory: five tabs, search and filters on top, "
                "statistics at the bottom."),
            h.img("33-memory-center.png",
                  "The memory center: “Facts”, “Meetings”, “Projects”, "
                  "“People” and “Tasks” tabs",
                  "wide"),
            h.table(
                ["Tab", "What is inside"],
                [
                    ["Facts", "All memory records with their scope (global / "
                     "project / person / meeting), type (decision, task, "
                     "deadline, open question and so on) and status (active, "
                     "pending, superseded, annulled). Search and filters by "
                     "scope, type and status sit above the list."],
                    ["Meetings", "A dated list of meetings: summary, duration, "
                     "number of extracted facts and a button to open the "
                     "journal file."],
                    ["Projects", "Projects with a description and notes: “New”, "
                     "“Archive”/“Unarchive”, “Make active”. The active project "
                     "is the default scope for new facts and recall."],
                    ["People", "Conversation partners and the facts linked to "
                     "them."],
                    ["Tasks", "Background memory jobs (extraction, embedding "
                     "reindexing, cleanup): status, attempt count, “Retry” for "
                     "failed ones, “Clear failed”. A long extraction shows a "
                     "live percentage over processed chunks and a “Stop” "
                     "button; an interrupted job resumes from where it stopped "
                     "without reprocessing finished chunks."],
                ]),
            h.p("The facts list supports multi-select (Ctrl/Shift or the "
                "“Select all” button): “Delete selected” erases all checked "
                "facts with a single counted confirmation, the Delete key does "
                "the same — cleaning a large list needs no per-record clicks."),
            h.p("Right-clicking a fact opens a context menu: “Show source” "
                "(the meeting and the transcript segment the fact came from), "
                "“Edit…”, “Mark as outdated”/“Mark as current” (version "
                "history is kept), “Delete…” (with confirmation, permanent), "
                "“Change scope”, “Change project”, “Add tag…”. The pin button "
                "raises the fact during recall, “History” shows the version "
                "chain."),
            h.p("The “Export…” and “Import…” buttons in the window dump memory "
                "to JSON or Markdown and load it back from JSON: projects and "
                "facts transfer in full, duplicates are skipped on import with "
                "an “imported / skipped” counter. This is how memory moves to "
                "another machine or gets archived. The status bar at the "
                "bottom always shows the totals: how many facts, how many "
                "meetings and how many jobs are queued."),

            h.h2("“Ask memory” — Ctrl+Shift+M"),
            h.p("The global hotkey " + h.kbd("Ctrl+Shift+M") + " opens the "
                "“Ask memory” window — it works outside a call too. The "
                "“Search” mode returns relevant facts as a list: with a score, "
                "a scope badge and a type. The “Answer” mode passes the "
                "question to the LLM, but the model answers from memory only "
                "and shows its sources. If memory holds nothing relevant, the "
                "window honestly says “This is not in the saved memory” without "
                "touching the model. A finished answer in the “ANSWER” block is "
                "copied with the “Copy answer” button (the visible text goes to "
                "the clipboard without markup) or with " + h.kbd("Ctrl+C") +
                " after clicking the answer."),
            h.img("34-ask-memory.png",
                  "The “Ask memory” window: a query, the source selector and "
                  "the found facts",
                  "wide"),

            h.h2("The pre-meeting brief"),
            h.p("When recording starts with memory on, a “Before the meeting” "
                "window comes up: the project, “Last call: N days ago”, the "
                "current facts and open questions/deadlines for the project, "
                "an editable meeting plan and two checkboxes — “Read memory in "
                "this meeting” and “Remember this meeting”. “Start meeting” "
                "passes the plan into the session, “Skip” closes the window "
                "without a brief. If there were no previous calls, the window "
                "says so — “this is the first meeting”."),
            h.p("On the first launch with memory on, the meeting-prep window "
                "also appears for a text chat. On an ordinary app restart the "
                "window does not reopen. If skipping the brief for text chats "
                "is enabled, the app honors that choice."),

            h.h2("The memory chip in the overlay"),
            h.p("The overlay's bottom bar shows a round memory indicator for "
                "the current meeting: gray — off, yellow — read-only or "
                "write-only, green — read and write. A click toggles the state "
                "for that meeting; " + h.kbd("Ctrl+Shift+G") + " does the "
                "same. The toggle is per-meeting: it does not touch the "
                "global checkboxes on the “Memory” tab."),

            h.h2("Retention and privacy"),
            h.ul([
                "“Transcript retention”: never / 7 / 30 / 90 days / until "
                "deleted manually — a background cleanup ages journals out "
                "automatically.",
                "“Extracted-memory retention”: no limit, 30/90 days or a "
                "custom number of days — expired facts are removed by a "
                "background task.",
                "“Default project for new meetings”: the scope new facts fall "
                "into; “No project” writes to global memory. The “＋”/“✎”/“🗑” "
                "buttons beside the combo create, rename and delete projects "
                "right from settings (deletion asks for confirmation: the "
                "project's facts are deleted with it).",
            ]),
            h.callout("warn", "Deletion is real",
                      "“Delete” in the memory center erases the record from "
                      "memory.db with no recycle bin and no restore. If the "
                      "memory matters — “Export…” to JSON first, then delete."),
            h.callout("info", "What leaves the machine",
                      "The memory.db file is entirely local. The only things "
                      "sent out are the extraction prompt (when the “Memory "
                      "model” is not off) and texts for embedding (when the "
                      "“OpenAI-compatible API” is selected). API keys are not "
                      "in memory or in the export by design — they live in "
                      "config.json, and only facts and projects are exported."),
        ])),
    ]
