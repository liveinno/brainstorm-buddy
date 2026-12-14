"""User manual fragment: the Summary, Agents and Diagnostics tabs,
the log window and troubleshooting common issues. Screenshots: 11-tab-summary.png,
12-tab-agents.png, 13-tab-diag.png, 15-log-window.png."""


def chapters(h):
    return [
        # ==================== 1. The Summary tab ====================
        (
            "Summary tab: who you are to the assistant",
            "".join([
                h.p("The Summary tab is your profile: who you are, what you can do "
                    "and what you can boast about. The assistant inserts this text "
                    "into agent prompts so that answers rely on real facts about "
                    "you rather than neural-network inventions. In an interview "
                    "this is the difference between \"an on-point answer with your "
                    "numbers\" and \"a pretty but borrowed story\"."),
                h.callout(
                    "info",
                    "This is not a meeting summary",
                    "Despite the name, the tab is not about meeting minutes. The "
                    "final meeting record is assembled separately — via the "
                    "\"AI meeting minutes\" button in the overlay. What you set "
                    "here is your \"candidate card\"."),
                h.img("11-tab-summary.png",
                      "Settings window, Summary tab: profile text and the \"can't do\" list",
                      "wide"),
                h.h2("What is configured here"),
                h.ul([
                    "\"Brief summary\" — a large text field. Write facts, numbers "
                    "and project names: the assistant takes data strictly from "
                    "here and invents nothing on top.",
                    "\"Can't do / avoid\" — topics you have not touched or do not "
                    "want to develop. If a question enters this zone, the "
                    "assistant will not wriggle out and drag in an unsuitable "
                    "project.",
                    "\"Save summary\" — applies the text to the current "
                    "configuration. For the changes to be written to config.json "
                    "and survive a restart, press the general \"Save\" button at "
                    "the bottom of the window afterwards.",
                ]),
                h.h2("How this works in answers"),
                h.p("The profile text is inserted into agent system prompts in "
                    "place of the {{USER_PROFILE}} placeholder. All built-in "
                    "agents of multi-agent scenarios (the Agents tab) already "
                    "contain this placeholder — fill in the summary once, and "
                    "every agent will see your cases, skills and \"can't do\" "
                    "zones."),
                h.p("Note: in single-assistant mode (when multi-agents are "
                    "disabled) the profile is not inserted into the prompt "
                    "automatically — the single presets from the Prompts tab work "
                    "off their own text."),
                h.callout(
                    "warn",
                    "Replace the demo summary",
                    "In a fresh install the fields are filled with a fictional "
                    "\"IT project manager\" example — it is a format sample, not "
                    "a template for you. Until you enter your own data, agents "
                    "will answer with facts from somebody else's biography."),
            ]),
        ),

        # ==================== 2. The Agents tab ====================
        (
            "Agents tab: multi-agent mode",
            "".join([
                h.p("By default BrainstormBuddy works as a single assistant: the "
                    "interlocutor's utterance goes to the LLM with the active "
                    "prompt preset, and you get one answer. The Agents tab "
                    "enables a different mode — several \"roles\" look at the "
                    "dialogue at once, and each answers only on its own topic."),
                h.img("12-tab-agents.png",
                      "Settings window, Agents tab: toggle, scenario and role list",
                      "wide"),
                h.h2("What is configured here"),
                h.ul([
                    "\"Enable multi-agents\" — the master switch. While it is "
                    "unchecked, the single assistant runs with the prompt from "
                    "the overlay.",
                    "\"Scenario\" — a drop-down list of ready-made role sets.",
                    "The scenario's agent list — cards with names; the checkbox "
                    "next to a name enables or disables a specific role.",
                ]),
                h.h2("Built-in scenarios"),
                h.table(
                    ["Scenario", "Roles inside", "What for"],
                    [
                        ["Interview",
                         "TechLead, HRD + Defense",
                         "TechLead gives a ready answer to technical and project "
                         "questions (STAR format, facts from the summary). HRD "
                         "stays silent on technical topics and answers HR "
                         "questions: motivation, weaknesses, money — plus a "
                         "\"Defense\" block under pressure."],
                        ["Brainstorm with analysts",
                         "Idea Generator, Critic, Moderator",
                         "Ideas and options, finding weak spots and risks, "
                         "structuring the discussion."],
                        ["Call with the customer",
                         "Product Manager, Customer Advocate, Tech Estimator",
                         "Requirements and user stories, defending the client's "
                         "interests, estimating technical complexity."],
                        ["Career consultation",
                         "Career Coach, Skills Analyst, Market",
                         "Career direction, skill gaps, demand and trends."],
                        ["One-on-one with the team lead",
                         "Active Listener, Goal Coach, Advocate",
                         "Help formulating thoughts, goals and OKRs, arguing "
                         "your position."],
                        ["Learning",
                         "Question Answering, Glossary, Notes",
                         "Lectures and trainings: stays silent during the "
                         "instructor's monologue, answers only explicit "
                         "questions, and in parallel keeps notes and term "
                         "explanations."],
                    ]),
                h.h2("How this looks in the overlay"),
                h.p("Agents answer only the interlocutor's questions — "
                    "utterances that contain a \"?\" or question words. Your own "
                    "speech (the \"[Microphone]\" label) and phrase fragments are "
                    "not commented on by agents: the overlay will show a "
                    "\"🎧 your utterance — noted in context\" mark, and the text "
                    "goes into the sliding context of the last six utterances "
                    "that all agents see."),
                h.p("Every agent may stay silent if the question is off-topic "
                    "for it. If all stay silent, the bubble will show \"(agents "
                    "stayed silent)\" — that is normal. In the Interview "
                    "scenario the answer is split into blocks: the main line "
                    "from TechLead, an \"HRD ADVICE\" card and a \"Defense\" "
                    "card — how to respond to manipulation and stress "
                    "questions."),
                h.callout(
                    "warn",
                    "Multi-agents = more requests",
                    "Each interlocutor question costs one request per enabled "
                    "agent. This burns tokens faster and hits the limits of "
                    "free API tiers more easily. On strict tiers leave one or "
                    "two of the most useful roles."),
                h.h2("Fine-tuning"),
                h.p("Role texts are edited not in the window but in the "
                    "configuration file: \"Open folder\" at the bottom of the "
                    "settings window → config.json → the \"MultiAgent\" section "
                    "→ \"Scenarios\". Each agent has SystemPrompt, MaxWords, "
                    "Tone, Style, Language. Inside SystemPrompt these "
                    "placeholders work: {{USER_PROFILE}} (your summary), "
                    "{{MAX_WORDS}}, {{STYLE}}, {{TONE}}, {{LANGUAGE}}."),
                h.callout(
                    "info",
                    "Where to see what agents answered",
                    "Every request and answer of every agent — with role name, "
                    "time and verdict — is written to the session \"LLM log\" on "
                    "the Diagnostics tab, and agent errors go to the general "
                    "log with the Agent category."),
            ]),
        ),

        # ==================== 3. The Diagnostics tab and the log window ====================
        (
            "Diagnostics tab and the log window",
            "".join([
                h.p("When something goes wrong, the first answer to \"why?\" "
                    "lives here. The Diagnostics tab has gathered everything "
                    "for self-checking and for talking to support: building an "
                    "anonymized archive, log verbosity switches and a live log "
                    "of LLM requests."),
                h.img("13-tab-diag.png",
                      "Settings window, Diagnostics tab: log collection, flags, LLM log",
                      "wide"),
                h.h2("The \"Logs for support\" block"),
                h.p("The \"Collect logs for support\" button packs into a zip "
                    "archive (the \"Documents\\BrainstormBuddy\" folder, which "
                    "opens automatically): system and active-engine details, "
                    "settings with keys and tokens cut out, anonymized log "
                    "files and an errors.txt error summary. If there were "
                    "crashes, the archive additionally includes crash.log "
                    "(the tail of the \"silent\" crash journal, up to 200 "
                    "lines, also anonymized) and crash-last.txt — the marker "
                    "of the last abnormal termination. The question-answer "
                    "history and transcriptions do NOT get into the archive — "
                    "it can be sent without giving away meeting contents. The "
                    "\"Open log folder\" button leads to where the files are."),
                h.callout(
                    "info",
                    "WER dumps — not in the archive, sent separately",
                    "Full dumps of native crashes (*.dmp, hundreds of "
                    "megabytes) are not put into the zip — the README.txt file "
                    "in the archive only lists the found dumps (name, date, "
                    "size) and the folders where they lie: "
                    "%APPDATA%\\BrainstormBuddy\\dumps and %LOCALAPPDATA%\\CrashDumps "
                    "(only BrainstormBuddy dumps are counted). If the crash "
                    "happens again — send the fresh .dmp separately: from it "
                    "support will see what exactly crashed."),
                h.h2("Logging settings"),
                h.ul([
                    "\"Keep log file\" — enabled by default; disabling "
                    "completely stops writing app.log to disk.",
                    "\"Verbose log\" — enables the Debug level: VAD "
                    "transitions, request bodies, sound levels. Keep it off in "
                    "normal work: more noise, and fragments of recognized "
                    "speech may end up in the file.",
                    "\"Files to keep (rotation)\" — how many app.log files to "
                    "keep (5 by default). A single file is limited to about "
                    "1 MB, after which it is renamed to app.1.log, app.2.log "
                    "and so on.",
                ]),
                h.h2("LLM log of the current session"),
                h.p("The lower half of the tab is a live feed of calls to the "
                    "model: each \"request → answer\" pair as a line with time, "
                    "model and duration (in multi-agent mode — one record per "
                    "agent with role name and status). New records on top, the "
                    "last 200 pairs are kept. The \"Clear\" and \"Copy\" "
                    "buttons are on the right above the field. The log is "
                    "session-bound: it is cleared on application restart."),
                h.h2("The \"Logs\" window"),
                h.p("A separate window for live observation: Ctrl+Shift+L or "
                    "the tray icon → \"Show logs\". It shows the last 500 "
                    "events of the internal buffer (lines of the form \"time | "
                    "level | category | message\") and catches up with new "
                    "ones in real time."),
                h.img("15-log-window.png",
                      "\"Logs\" window: level filter, autoscroll, colored entries",
                      "wide"),
                h.ul([
                    "\"Level\" — a filter: \"All\", \"Info+\", \"Warn+\", "
                    "\"Error only\". Changing the filter rebuilds the list "
                    "from the buffer.",
                    "\"Autoscroll\" — the list follows the tail; uncheck it to "
                    "read the middle calmly.",
                    "\"Pause\" — stops adding new events to the list (they are "
                    "still written to the file as usual).",
                    "\"Clear\" — clears only the visible list; it does not "
                    "touch the buffer or the file.",
                    "\"Copy\" — puts the entire event buffer as text into the "
                    "clipboard, handy for attaching to a support email.",
                    "\"Open folder\" — Explorer in the log directory.",
                ]),
                h.p("Lines are colored by level: Debug — grey, Info — blue, "
                    "Warn — yellow, Error — red and bold. The category in "
                    "square brackets hints at the subsystem: Audio (sound), "
                    "Ai and Answer (LLM requests), Stt and LocalStt "
                    "(recognition), UI, Loop, Agent, Config, Diag."),
                h.callout(
                    "info",
                    "Where the log files are",
                    "%AppData%\\BrainstormBuddy\\logs\\app.log — the current "
                    "file, with archived app.1.log…app.4.log next to it. The "
                    "exact path is printed on the \"About\" tab, which also "
                    "has an \"Open log folder\" button. If the main directory "
                    "suddenly becomes unwritable, the application switches to "
                    "%TEMP%\\BrainstormBuddy\\logs after three failed attempts "
                    "and leaves a note about it in the log itself."),
            ]),
        ),

        # ==================== 3.5. The History tab ====================
        (
            "History tab and the meeting journal",
            "".join([
                h.p("BrainstormBuddy continuously writes the meeting to disk "
                    "from the very start: every recognized interlocutor "
                    "utterance, your utterance and every assistant answer is "
                    "appended to a journal file as a separate line. Writing is "
                    "done in \"open-append-close\" mode with a forced flush to "
                    "disk — so the journal survives a freeze, a killed process "
                    "and even a sudden PC reboot. You do not need to press "
                    "anything: the history saves itself."),
                h.p("Each meeting is a separate file %AppData%\\BrainstormBuddy\\meetings\\"
                    "yyyy-mm-dd_hh-mm-ss.jsonl. A new file is opened when the "
                    "application starts and after \"Clear history (new chat)\" "
                    "in the overlay."),

                h.h2("Where to look"),
                h.p("The meeting list lives on the History tab in settings "
                    "(a left-menu item, between \"Diagnostics\" and \"About\") — "
                    "the \"Open\", \"Delete selected\" and \"Open folder\" "
                    "buttons are there too. The list supports multiple "
                    "selection (Ctrl/Shift+click); \"Select all\" highlights "
                    "the whole list; mass deletion asks for confirmation and "
                    "erases meetings together with their journal files. The "
                    "full history window opens by double-clicking a meeting, "
                    "via the \"Open\" button or from the tray — \"Meeting "
                    "history\"."),
                h.img("36-tab-history.png",
                      "History tab: meeting list, search and journal management",
                      "wide"),

                h.h2("The \"Meeting history\" window"),
                h.p("It is organized like \"File transcription\": on the left "
                    "a list of meetings with date, duration and utterance "
                    "count; on the right — the selected meeting. The "
                    "transcript is formatted with timestamps and roles "
                    "(Interlocutor / You / AI). The buttons above the text: "
                    "\"Copy all\" to the clipboard, \"Download .txt\" — export "
                    "to a file, \"Delete\" — erases the meeting from disk "
                    "(also available in the list's context menu)."),
                h.img("37-meeting-history.png",
                      "\"Meeting history\" window: meeting list on the left, "
                      "transcript of the selected meeting on the right",
                      "wide"),
                h.h2("AI summary of a meeting"),
                h.p("The bottom panel assembles the meeting record through "
                    "the current LLM provider: decisions, tasks, agreements. "
                    "Long transcripts are automatically cut into fragments "
                    "and merged map-reduce style (progress is visible in the "
                    "window). The finished summary is saved in the meeting "
                    "metadata and shown on the next open; the \"Copy all\"/"
                    "\"Download .txt\" buttons work for it too."),
                h.callout(
                    "info",
                    "What is written to the journal",
                    "The journal writes ALL utterances regardless of karaoke "
                    "visibility filters — it is an audio recording of the "
                    "meeting in text, not a copy of the screen. The karaoke "
                    "preview demo feed is not written to the journal. If the "
                    "journal is partially corrupted, the history window skips "
                    "broken lines and shows the rest."),
            ]),
        ),

        # ==================== 4. Common issues ====================
        (
            "Common issues and what to do about them",
            "".join([
                h.p("We have collected typical situations and quick checks. "
                    "The general order is: look at the status in the overlay "
                    "→ open the logs (Ctrl+Shift+L) → find lines of the needed "
                    "category → fix per the table below."),
                h.h2("Sound and recognition"),
                h.table(
                    ["Symptom", "Cause and what to do"],
                    [
                        ["\"Microphone unavailable\" notification",
                         "The microphone is held by another program or disabled "
                         "in Windows. Close applications holding the "
                         "microphone, check microphone access in Windows "
                         "privacy settings and reselect the device: Settings "
                         "→ Audio."],
                        ["\"Loopback device unavailable\" notification, only your own voice is heard",
                         "System sound could not be captured — the application "
                         "works only with the microphone, and interlocutor "
                         "utterances are not recognized. Check that sound is "
                         "output to the default device (not HDMI/monitor "
                         "without speakers) and that sound is not muted by "
                         "the \"Speaker off\" button in the overlay."],
                        ["Speech is there, but nothing appears in the overlay",
                         "Utterances shorter than ~0.4 seconds are discarded "
                         "as clicks and noise — speak in full phrases. Next: "
                         "enable \"Verbose log\" and watch the Audio/Worker "
                         "categories — whether there is VAD: speech start/end "
                         "and what RMS the signal has. If RMS is below the "
                         "threshold, lower the sensitivity threshold on the "
                         "Audio tab. If the utterance was recognized but the "
                         "answer is empty — that is about the LLM already, "
                         "see below."],
                        ["First utterances are recognized slowly",
                         "The recognition engine warms up at start: wait for "
                         "the \"✓ Recognition ready — speak\" status. If an "
                         "external STT server (Docker) is selected — the first "
                         "request spins up the container; if the server is "
                         "unavailable, the application falls back to the "
                         "built-in engine itself and reports it with a "
                         "notification."],
                    ]),
                h.h2("Assistant answers"),
                h.table(
                    ["Symptom", "Cause and what to do"],
                    [
                        ["\"No connection to server\" status",
                         "The application could not reach the LLM BaseUrl: no "
                         "internet, the local server (Ollama etc.) is not "
                         "running, the port/address is wrong. Check the "
                         "connection and address on the API tab with the "
                         "\"Check connection\" button. The error does not "
                         "crash anything — the application keeps listening."],
                        ["Error 401 in the answer bubble",
                         "\"Wrong key, model not supported by the provider, or "
                         "an extra prefix in the model ID\". Compare the key "
                         "on the API tab and the model ID: remove prefixes "
                         "like \"opencode-zen/…\", check that the model "
                         "actually exists at this provider."],
                        ["Error 402 — \"limit/balance exhausted\"",
                         "Top up the balance at the provider or switch to "
                         "another model (Settings → API)."],
                        ["Error 429 — \"request rate limited\"",
                         "Provider rate limit. Wait, change the model/tier; "
                         "in multi-agent mode reduce the number of enabled "
                         "roles — each question spawns a request per agent."],
                        ["\"Model returned an empty answer\"",
                         "A common picture with reasoning models: the whole "
                         "limit went into \"thinking\". Increase the response "
                         "token limit or switch to a regular chat model."],
                        ["Answers take a long time",
                         "Check the time in the LLM log on the Diagnostics "
                         "tab: request and answer lines will show where it "
                         "stalls — STT or the model itself. The first answer "
                         "after launch is usually slower: the model and "
                         "engine are warming up. On free tiers check whether "
                         "you are hitting limits (429)."],
                        ["\"(agents stayed silent)\" / \"🎧 your utterance — noted in context\"",
                         "This is not an error but multi-agent logic: agents "
                         "stay silent on other roles' topics, and your own "
                         "utterances and non-questions go only into the "
                         "dialogue context. If agents stay silent on an "
                         "explicit question — check that the needed role's "
                         "checkbox is set on the Agents tab."],
                    ]),
                h.h2("Window and visibility"),
                h.table(
                    ["Symptom", "Cause and what to do"],
                    [
                        ["Overlay is visible on screen sharing",
                         "Capture protection works on Windows 10 version 2004 "
                         "and newer. Check the OS version and, if needed, "
                         "enable \"photo mode\" (Ctrl+Shift+C): it hides the "
                         "overlay from recording and screen sharing; a second "
                         "press restores visibility."],
                        ["Overlay lost / window went off-screen",
                         "The overlay hides to the tray: bring it back by "
                         "double-clicking the icon or with Ctrl+Shift+H. If "
                         "the window opened beyond the screen edge, changing "
                         "the position on the Overlay tab helps."],
                    ]),
                h.h2("If that did not help"),
                h.ol([
                    "Open the logs (Ctrl+Shift+L), set the \"Warn+\" filter "
                    "and reproduce the problem.",
                    "If the logs are empty — check that \"Keep log file\" is "
                    "enabled on the Diagnostics tab; for a deep dive "
                    "temporarily enable \"Verbose log\" and repeat.",
                    "Press \"Collect logs for support\" on the Diagnostics "
                    "tab — the diagnostics_*.zip archive in "
                    "\"Documents\\BrainstormBuddy\" is already anonymized and "
                    "ready to send to support.",
                ]),
            ]),
        ),
    ]
