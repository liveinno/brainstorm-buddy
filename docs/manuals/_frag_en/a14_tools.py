"""English user guide chapter: the assistant's tools."""


def chapters(h):
    return [
        (
            "Assistant tools",
            "".join(
                [
                    h.p(
                        "The voice assistant and the main chat share one tool catalog: "
                        "memory and meetings, documents, MCP servers, web search and web "
                        "pages, the browser, the Buddy window, local files, launching "
                        "programs and commands, and screen observation. Every call goes "
                        "through the same check pipeline: call scope, tool availability, "
                        "policy and — in “ask” mode — user confirmation. Only then does "
                        "execution run."
                    ),
                    h.p(
                        "While the assistant works through several steps, the progress "
                        "indicator stays inside the current answer. The top bar and the "
                        "bottom line do not repeat that indicator. After the answer "
                        "finishes, no service list of available tools is printed."
                    ),
                    h.p(
                        "A clean install starts with nine factory values for this "
                        "section: three policies (voice assistant, main chat, memory "
                        "tools) — AskEach; three opt-in toggles (OS commands, screen "
                        "observation, window control) — off; the FileRoots list contains "
                        "exactly one root — “Documents\\BrainstormBuddy\\Workspace”; the "
                        "voice-command and allowed-OS-command lists are empty. For one "
                        "answer the assistant gets up to 24 steps, 300 seconds of active "
                        "work and a total budget of 2 million tokens. Saved limits are "
                        "not changed — set your own in settings."
                    ),
                    h.h2("Schedules"),
                    h.p(
                        "On the “Schedules” tab the run time is picked from a drop-down "
                        "list. Recurring schedules (daily, on weekdays, on an interval) "
                        "and a one-off run at a chosen time are available — pick “Once” "
                        "and set the date in the calendar field: clicking opens a popup "
                        "month where a day is chosen with one click. A one-off job does "
                        "not repeat after it runs. The assistant can create, find, "
                        "change and delete such a job on request in the chat."
                    ),
                    h.p(
                        "A new job gets 50 steps and 300 seconds by default. More is "
                        "allowed: for example, 300 steps for a long job."
                    ),
                    h.p(
                        "A job's tool list contains the whole available catalog, "
                        "including the browser. Choosing a tool in a schedule does not "
                        "override its access policy or its connection settings. A job "
                        "that sends a screenshot to Telegram needs a connected browser, "
                        "a configured Telegram and the tools allowed."
                    ),
                    h.h2("Access policies"),
                    h.p(
                        "On the “Voice” tab, the “Tools” section sets separate modes "
                        "for the voice assistant, the main chat and the memory tools. "
                        "Requests the voice assistant delegates to the main chat are "
                        "checked against the stricter of the two policies — a denial "
                        "on either side denies the call."
                    ),
                    h.table(
                        ["Mode", "Behavior"],
                        [
                            [
                                "AskEach (default)",
                                "Before each call a card appears in the overlay: the "
                                "tool name, who calls it and a short description of the "
                                "arguments. “Allow” works once — the next call asks "
                                "again. Closing or canceling the card is a refusal.",
                            ],
                            [
                                "AllowAll",
                                "Calls run directly — no card is shown, including for "
                                "OS commands and file deletion. The safety shields "
                                "stay: file roots, the OS-command and screen-observation "
                                "toggles, tool availability. Submitting forms and "
                                "entering credentials in the browser are still declined "
                                "without a confirmed card — browser.act needs AskEach "
                                "for those.",
                            ],
                            [
                                "Deny",
                                "The tools are unavailable to that side; the assistant "
                                "honestly reports that the action is denied by policy.",
                            ],
                        ],
                    ),
                    h.p(
                        "Only one confirmation card may wait for an answer at a time: "
                        "a repeated call in that moment is rejected with a readable "
                        "status."
                    ),
                    h.p(
                        "Below the base modes sit targeted overrides: the per-group "
                        "table sets a policy for a whole tool group (or “Inherit” — "
                        "then the side's base mode applies), and the per-tool table "
                        "sets a policy for a specific tool. A per-tool override beats "
                        "the group one, and the group one beats the base mode."
                    ),
                    h.h2("File roots"),
                    h.p(
                        "The file_read, file_grep, file_write, file_rename and "
                        "file_delete tools work only inside the allowed folders — the "
                        "FileRoots list in settings (one path per line; the list is "
                        "edited right in the field: add a line with a new path or "
                        "remove an unneeded one). An empty list turns the file tools "
                        "off completely. Paths are checked for “..” traversal, "
                        "symlinks and junction points; deletion goes only to the "
                        "Windows recycle bin. Confirmation is required in AskEach "
                        "mode."
                    ),
                    h.p(
                        "The canonical working folder for user files is "
                        "“Documents\\BrainstormBuddy\\Workspace”. On a clean install it "
                        "is created at first launch and lands in FileRoots as the only "
                        "line: the assistant can read and write files in it right "
                        "away. For already existing profiles the roots list is not "
                        "changed — an empty list is treated as a deliberate ban on "
                        "file tools; add the folder manually if you want it."
                    ),
                    h.p(
                        "When the assistant requests a file outside the allowed roots, "
                        "a consent card with three options appears in the chat: "
                        "“No” (Deny) — the call is rejected, nothing is remembered; "
                        "“Allow once” (AllowOnce) — access to that path for that call "
                        "only, also without remembering; “Always for this folder” "
                        "(AlwaysForFolder) — the containing folder is saved to the "
                        "FileRoots list (persistent across restarts, removable in "
                        "settings), after which the path is re-checked. System, "
                        "secret and profile directories cannot be opened through the "
                        "card at all. The same pattern applies to untrusted actions "
                        "(web content, screen, OS commands): the card shows what "
                        "exactly the tool is about to do, and the decision is the "
                        "user's."
                    ),
                    h.p(
                        "file_read returns the chosen line range with numbers. For a "
                        "large file the assistant can first locate the needed place "
                        "with file_grep and then read the neighboring lines. The "
                        "built-in search is implemented in C# and does not require "
                        "installing grep."
                    ),
                    h.h2("Memory: read versus write"),
                    h.p(
                        "The memory tools are split by side of effect. Reading — "
                        "memory_search (search facts, people and agreements), "
                        "meetings_search (search past meeting journals) and "
                        "memory_source_read (the original text of a fact or a meeting "
                        "fragment by id). They change nothing and run without cards "
                        "under AllowAll. Writing — memory_save: the fact enters "
                        "long-term memory bound to the current meeting and takes part "
                        "in the answers of the next calls. Writing only works when "
                        "“Remember this meeting” is on for the meeting; searching past "
                        "meetings in answers is governed by its own checkbox on the "
                        "“Memory” tab."
                    ),
                    h.p(
                        "The AllowAll policy is not full trust: as soon as untrusted "
                        "input appears in the run (the result of web_*, "
                        "screen_vision/ocr, the browser or output marked tainted), "
                        "high-risk calls — os_command, launching programs, writing "
                        "and deleting files, browser actions, sending to Telegram — "
                        "still get a confirmation card. Untrusted content is wrapped "
                        "in the &lt;untrusted_data&gt; marker, and the sticky flag is "
                        "not cleared until the answer ends: outside text cannot "
                        "“allow itself”."
                    ),

                    h.h2("Voice commands"),
                    h.p(
                        "The “Tools” section configures custom phrases: a title, "
                        "synonyms and a binding to a tool with arguments in JSON "
                        "format. If a recognized utterance matches a phrase in full, "
                        "the command runs directly through the voice assistant's "
                        "policy — without calling the model. For example, “mute the "
                        "microphone” or “minimize the window”. Fully empty unfilled "
                        "cards are skipped when settings are saved; the voice-command "
                        "list can also be managed through the assistant itself (the "
                        "voice_commands.list / upsert / delete tools)."
                    ),
                    h.h2("OS commands"),
                    h.p(
                        "The os_command and app_launch tools (running allowed "
                        "commands and programs) are enabled by a separate “OS "
                        "commands” checkbox and are off by default: until it is set, "
                        "the tools are unavailable to both sides regardless of "
                        "policy. A card with the command appears in AskEach mode; "
                        "under AllowAll the command runs immediately."
                    ),
                    h.p(
                        "Tool execution limits are available in settings. Python runs "
                        "through os_command when Python is installed, OS commands are "
                        "enabled and the policy allows the call. Setting a limit does "
                        "not replace permission to run a command."
                    ),
                    h.h2("Links to settings"),
                    h.p(
                        "The assistant can find a parameter and add a link to it in "
                        "the answer. The link opens the right tab, scrolls it to the "
                        "field and highlights the field itself. That is how you get "
                        "to the answer limit, the allowed folders or the tool "
                        "restrictions without digging through the tabs by hand."
                    ),
                    h.h2("Screen observation"),
                    h.p(
                        "The desktop_list_windows and desktop_observe tools — listing "
                        "open windows and reading a window's content through UI "
                        "Automation accessibility (with an OCR fallback) — are enabled "
                        "by a separate “Screen observation” checkbox and are off by "
                        "default."
                    ),
                    h.h2("Service tools"),
                    h.p(
                        "voice.listen and voice.stop start and stop the Omni voice "
                        "session, buddy.screenshot captures the overlay, screen.ocr "
                        "runs screen recognition, memory.source_read opens the source "
                        "of a fact or a meeting by identifier — all of them pass the "
                        "same check and policy pipeline."
                    ),
                    h.h2("Screen vision (screen_vision) and Telegram"),
                    h.p(
                        "The screen_vision tool (first-tier priority for Omni and the "
                        "main chat) takes a screenshot and passes it to a vision model "
                        "to describe the interface, text and errors precisely without "
                        "OCR blur; if the current model does not accept images, "
                        "Windows OCR is used automatically. For the Telegram "
                        "integration there are telegram.send_message, "
                        "telegram.send_photo (including the capture_screen quick "
                        "screenshot), telegram.send_audio, telegram.send_video, "
                        "telegram.send_document and telegram.send_voice tools, plus "
                        "modern message formatting (HTML with expandable quotes and "
                        "spoilers, MarkdownV2 and plain text with automatic fallback "
                        "on a markup error). Sending and the markup mode are managed "
                        "in Settings → Telegram."
                    ),
                    h.h2("Browser"),
                    h.p(
                        "The browser tools work through a local Browser Relay: its "
                        "address is set by the BUDDY_BROWSER_RELAY environment "
                        "variable. If the relay is unreachable, Buddy itself starts "
                        "the installed Edge, Chrome or Chromium (in that order; the "
                        "path can be set with BUDDY_BROWSER_EXE) with a separate "
                        "browser-profile and drives it with the built-in CDP client "
                        "over the Chrome DevTools Protocol — your main browser "
                        "profile is not touched, and only the process Buddy started "
                        "is terminated. With neither a relay nor a browser, the "
                        "tools honestly report the reason. Arbitrary JavaScript is "
                        "not executed — a fixed command set is available: open, list "
                        "tabs, page snapshot, screenshot, act (click, type, scroll, "
                        "navigate), close. A separate web_fetch tool reads a page's "
                        "text by link without any browser at all (32 KB limit, "
                        "protection against SSRF to private addresses)."
                    ),
                    h.h2("The voice prompt"),
                    h.p(
                        "Editing the voice assistant's system prompt lives in the "
                        "common “Prompts” settings section, next to the main chat's "
                        "prompt. The “Voice” tab keeps a button that jumps to it; the "
                        "presets (strict and balanced) and the reset are kept."
                    ),
                ]
            ),
        ),
    ]
