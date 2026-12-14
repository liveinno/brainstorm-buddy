# -*- coding: utf-8 -*-
# English user guide fragment: getting started — install/first launch,
# the overlay window and a live session.
# Screenshots used here: 10-tab-about, 01-overlay-idle, 02-overlay-answer.


def chapters(h):
    return [
        (
            "Installation and first launch",
            "".join(
                [
                    h.h2("What gets installed"),
                    h.p(
                        "BrainstormBuddy is an assistant for live calls: it listens to "
                        "meeting audio (speakers and your microphone), recognizes speech, "
                        "sends questions to a language model and shows answer hints in a "
                        "semi-transparent overlay above other windows. By default Buddy asks Windows "
                        "to exclude the overlay from screen capture. Check your sharing preview before the call."
                    ),
                    h.p(
                        "The installer is a single BrainstormBuddy-Setup-Full.exe built on "
                        "Inno Setup. Everything required — including the .NET runtime — is "
                        "bundled inside; no additional components must be installed."
                    ),
                    h.callout(
                        "info",
                        "System requirements",
                        "Windows 10 or newer, 64-bit only. Overlay stealth during screen "
                        "sharing requires Windows 10 2004 (build 19041) or newer.",
                    ),
                    h.h2("One installer variant — Full"),
                    h.p(
                        "The distribution ships as a single installer, "
                        "BrainstormBuddy-Setup-Full.exe. It bundles the local "
                        "offline speech-recognition models GigaAM v3 (Russian) and "
                        "Whisper large-v3-turbo (English and mixed speech, file "
                        "transcription): both work offline right after the first launch. "
                        "The speech models do not require a separate download. A cloud language "
                        "model or an external speech service still needs a working connection."
                    ),
                    h.table(
                        ["Bundled", "Purpose"],
                        [
                            [
                                "GigaAM v3 (~215 MB)",
                                "Default engine for live speech recognition "
                                "(Russian and mixed speech).",
                            ],
                            [
                                "Whisper large-v3-turbo (~575 MB)",
                                "Audio/video file transcription, English speech; "
                                "punctuation and precise timestamps.",
                            ],
                            [
                                "Nemotron + nemo-speech",
                                "Speaker separation (S1/S2/…) in the transcript.",
                            ],
                            [
                                "Silero TTS",
                                "Offline voice for the spoken assistant.",
                            ],
                        ],
                    ),
                    h.h2("Running the installer"),
                    h.p(
                        "Launch BrainstormBuddy-Setup-Full.exe. The first window offers "
                        "the wizard language (Russian or English). Next the wizard asks "
                        "for the install scope: 'for all users' (requests administrator "
                        "rights, default folder Program Files\\BrainstormBuddy) or "
                        "'just for me' — no UAC prompt, folder "
                        "%LOCALAPPDATA%\\Programs\\BrainstormBuddy."
                    ),
                    h.p("Review the components and optional startup task. If the installer offers ffmpeg, "
                        "include it for WebM, MKV and Opus recordings. Review the destination, choose Install "
                        "and wait for the finish page. On an existing installation the wizard identifies an "
                        "upgrade, a repair of the same version or a downgrade; read the version numbers before continuing."),
                    h.h2("Where files live"),
                    h.table(
                        ["What", "Path"],
                        [
                            [
                                "Program",
                                "{app} — Program Files\\BrainstormBuddy or "
                                "%LOCALAPPDATA%\\Programs\\BrainstormBuddy",
                            ],
                            [
                                "Profile data (config, memory, meetings)",
                                "%APPDATA%\\BrainstormBuddy "
                                "(BUDDY_DATA_DIR environment variable overrides it)",
                            ],
                            [
                                "Configuration file",
                                "%APPDATA%\\BrainstormBuddy\\config.json "
                                "(schema version 17, auto-migrated on load)",
                            ],
                            [
                                "Space workspaces",
                                "%APPDATA%\\BrainstormBuddy\\spaces\\<space-slug>",
                            ],
                            [
                                "Assistant working folder (FileRoots default)",
                                "Documents\\BrainstormBuddy\\Workspace — created and "
                                "added to FileRoots on a clean install",
                            ],
                            [
                                "Exports and backups",
                                "Documents\\BrainstormBuddy",
                            ],
                            [
                                "Logs",
                                "%APPDATA%\\BrainstormBuddy\\logs "
                                "(opened from the Diagnostics tab)",
                            ],
                        ],
                    ),
                    h.h2("Profile reset during installation"),
                    h.p(
                        "If the default profile in %APPDATA%\\BrainstormBuddy contains data, the wizard "
                        "offers Keep my profile (default) or Delete all default BrainstormBuddy profile data. "
                        "Keep preserves meetings, transcripts, memory and settings. Delete, after confirmation, "
                        "removes those items and the logs, cache and models inside that profile. If config.json "
                        "exists, Setup backs up only that file in Documents\\BrainstormBuddy. Existing exports, "
                        "documents and folders outside the profile are not deleted."
                    ),
                    h.callout(
                        "warn",
                        "Profile reset is irreversible",
                        "The configuration backup cannot restore a meeting or its memory. Before a reset, "
                        "create and check a full profile archive in Settings → Backup and transfer. "
                        "If reset fails, do not launch the app: some data may already be gone. "
                        "Read the installer error before trying again.",
                    ),
                    h.h2("First launch"),
                    h.ol([
                        "Start BrainstormBuddy from Setup or the Start menu. Look for the overlay and the tray icon near the clock; expand the hidden icons if necessary.",
                        "Use the first-run tour to locate the input and Settings. To repeat the tour, use Start tutorial in Settings.",
                        "Open Settings → API. Choose a provider, model and, if required, an API key. Use Check connection and then Save. Bundled local speech recognition needs no API key.",
                        "Wait for speech recognition to finish warming up. Test with a short phrase before joining a call. If there is no transcript, check the microphone and the playback device on the Audio page.",
                    ]),
                    h.img("10-tab-about.png", "Settings: installed version and product information", "medium"),
                ]
            ),
        ),
        (
            "The overlay — the main window",
            "".join(
                [
                    h.h2("What the overlay is"),
                    h.p(
                        "After launch BrainstormBuddy shows a compact semi-transparent "
                        "window that stays above other applications. This is the "
                        "overlay: it listens to the meeting, collects the transcript "
                        "and renders answers as bubbles. Drag a free part of the header to move the "
                        "window; drag its edge to resize it. To reuse the position next time, enable "
                        "Remember window position and size and choose the custom position in Settings."
                    ),
                    h.p(
                        "The camera in the header temporarily allows capture. While it is on, "
                        "minimising sends the overlay to the taskbar rather than the tray. Turn it "
                        "off after taking your screenshot and check the preview again."
                    ),
                    h.img("01-overlay-idle.png", "The overlay waiting for speech", "wide"),
                    h.h2("Window elements"),
                    h.ul(
                        [
                            "Status strip — recording/STT/LLM indicators; a dimmed "
                            "state means the session is paused.",
                            "Question and answer bubbles — the recognized question and "
                            "the model's reply, rendered as markdown.",
                            "Footer — optional session statistics row "
                            "('tokens this meeting / context / clock'); off by default, "
                            "toggle in Settings.",
                            "Ctrl+Shift+H hides or shows the overlay; Ctrl+Shift+S opens Settings. Hiding is not pausing.",
                        ]
                    ),
                    h.callout(
                        "info",
                        "Defaults that changed in 2.62.0",
                        "On a clean profile several informational rows start disabled: "
                        "window-geometry restore, meeting sources under answers, "
                        "voice-stage timings and the session-stats footer are all off "
                        "until enabled in Settings. Existing profiles keep their "
                        "previous values.",
                    ),
                ]
            ),
        ),
        (
            "A working session: how a call runs",
            "".join(
                [
                    h.h2("The pipeline"),
                    h.p(
                        "A session goes through four stages. Capture records system "
                        "audio and the microphone. STT turns the audio into text. "
                        "Question detection splits the stream into the other party's "
                        "replicas and finds questions. The LLM stage sends a question "
                        "with context (profile, memory, tools) to the model and renders "
                        "the answer in a bubble."
                    ),
                    h.p(
                        "Local recording and built-in recognition do not need the internet. The API "
                        "page selects where model requests go. Check the separate STT settings before "
                        "sending audio to an external recognizer."
                    ),
                    h.h2("Starting and stopping"),
                    h.p(
                        "When the status reads Listening, say a short question or play it through the "
                        "selected output device. Look for a transcript, then a reply. Ctrl+Shift+P "
                        "pauses or resumes listening. Pause when an unrelated conversation starts; "
                        "hiding the window alone does not stop capture. Open History to review recorded exchanges."
                    ),
                    h.h2("Getting an answer on demand"),
                    h.p(
                        "Besides automatic question detection you can ask directly: "
                        "type into the overlay input or press the voice-command hotkey "
                        "and speak. Manual questions are answered through the same "
                        "pipeline and are also saved into the meeting journal."
                    ),
                    h.h2("Thread goal (/goal)"),
                    h.p(
                        "The Goal button in the thread bar — or the \"/goal <text>\" "
                        "command in the input field — starts background task execution: "
                        "the assistant works step by step in the current thread's context, "
                        "using the selected model and the main chat's permitted tools. "
                        "Switching threads neither cancels nor moves the goal."
                    ),
                    h.p(
                        "Commands: \"/goal pause\" pauses, \"/goal resume\" continues, "
                        "\"/goal status\" shows state, \"/goal drop\" discards the goal. "
                        "The state is visible in the thread; when a run stops at a limit "
                        "the partial result is kept, and for table jobs Buddy reports how "
                        "many rows are confirmed by direct links to the cards read."
                    ),
                    h.p(
                        "Your next messages in the thread steer the running goal. Images "
                        "can be attached to a goal (paperclip in the input field): the "
                        "first files within the limit are taken, and the model must accept "
                        "images; total attachments are capped at roughly 3 MiB — on "
                        "overflow Buddy asks to shrink or remove some, and unavailable "
                        "files stop the goal with a clear message. A goal needs the "
                        "main-chat LLM and tools enabled; with them off the goal is saved "
                        "but does not start."
                    ),
                ]
            ),
        ),
    ]
