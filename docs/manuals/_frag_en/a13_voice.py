"""English user guide chapter: the Omni voice mode."""


def chapters(h):
    return [
        (
            "The Omni voice mode",
            "".join(
                [
                    h.p(
                        "The Omni voice window is a separate live dialog with a voice model. "
                        "It works alongside the main overlay: the voice model listens to the "
                        "selected sources, shows subtitles and answers through the audio "
                        "output. Open the window with Ctrl+Shift+V, the wave button in the "
                        "overlay's bottom bar next to “Memory”, or the “Voice mode” item in "
                        "the tray menu. When the window is shown, an inactive session starts "
                        "automatically. The wave button is a full session toggle: during a "
                        "live session another click ends it and hides the window; with no "
                        "session it opens the window and starts one. To hide the window "
                        "without stopping the session, use the “Hide” button in the header, "
                        "Ctrl+Shift+V again, or the tray item."
                    ),
                    h.h2("What the window shows"),
                    h.table(
                        ["Area", "Purpose"],
                        [
                            [
                                "Status pill",
                                "Shows “Waiting”, “Listening”, “Thinking”, “Main LLM”, "
                                "“Speaking”, “Reconnecting…” or “Error”. With the local "
                                "cascade the actual TTS engine and backend appear below it.",
                            ],
                            [
                                "Sphere",
                                "A live level indicator for the microphone, the meeting "
                                "sound and the voice output. It is an indicator, not a "
                                "button.",
                            ],
                            [
                                "Subtitles",
                                "The current utterance is shown in at most two lines. "
                                "The previous utterance briefly stays dimmed and then "
                                "fades out.",
                            ],
                            [
                                "Header",
                                "Buttons in order: photo/stealth (excludes the window "
                                "from screen capture), then minimize/restore, “Hide” — "
                                "remove the window without stopping the session, and the "
                                "cross — end the session and close. Photo/stealth sits "
                                "immediately before “Minimize”.",
                            ],
                            [
                                "Bottom bar",
                                "Microphone, meeting sound (loopback), answer interrupt, "
                                "settings and session end.",
                            ],
                        ],
                    ),
                    h.callout(
                        "warn",
                        "Hide does not mean stop",
                        "The “Hide” button in the header, pressing Ctrl+Shift+V again and "
                        "the tray item “Voice mode” only hide the window — the session "
                        "keeps listening. A full stop is the cross in the header, the "
                        "“End voice session” button in the bottom bar, or another click "
                        "on the overlay's wave button. “Stealth” only excludes the window "
                        "from screen capture.",
                    ),
                    h.h2("Subtitles and controls"),
                    h.ul(
                        [
                            "The bottom line holds the current utterance with the role "
                            "“You” or “Omni”. Long text wraps; the start of an old "
                            "utterance is clipped on a sentence or word boundary, so the "
                            "fresh tail stays visible.",
                            "When the utterance changes, the previous line moves up, "
                            "stays for about a second and fades. The internal “System” "
                            "role is never shown to the user.",
                            "The “Interrupt Omni's answer” button cuts the current answer "
                            "and clears the audio tail still playing. Voice barge-in does "
                            "the same automatically when enabled in settings; the cancel "
                            "applies only to a live answer — without one, no extra frames "
                            "are sent to the provider.",
                            "The Omni window obeys voice commands and differs from the "
                            "main LLM window: “minimize”/“come back” collapse and restore "
                            "it, “hide” removes it from the screen, and “close” or “good "
                            "bye” end the voice mode (Omni finishes the current utterance) "
                            "— the main agent and its overlay keep working. The main "
                            "window can only be minimized and restored by voice — the "
                            "tools refuse to close it. A collapsed header and minimizing "
                            "with the window button do not interrupt the conversation: "
                            "the session keeps listening.",
                            "The “Photo/stealth” button controls excluding the window "
                            "from screen capture. The session and the sound continue.",
                            "Window transparency is set by its own “Window opacity” "
                            "slider on the “Voice” tab (0.25 — almost transparent, 1.0 — "
                            "opaque). It applies to the whole window immediately without "
                            "restarting the session, is saved to the config, is unrelated "
                            "to the main overlay's opacity and does not disable stealth.",
                        ]
                    ),
                    h.h2("Cloud mode and the local cascade"),
                    h.p(
                        "In Settings → “Voice mode (Omni)” choose the transport. Cloud "
                        "Omni mode connects to a compatible realtime WebSocket API. The "
                        "local cascade works inside the process: GigaAM v3 recognizes "
                        "speech, an OpenAI-compatible server generates the answer and a "
                        "local TTS voices it. For a local LLM point at a server like "
                        "http://localhost:1234/v1 or enable “Same as the main LLM”; the "
                        "local chain does not start a Python sidecar. For "
                        "api.aimlapi.com all five realtime models in the gateway's "
                        "catalog are available — GPT Realtime 2.1 and 2.1 Mini, Grok "
                        "Voice Think Fast 2.0, GPT-Live and Gemini 3.8 Live. The protocol "
                        "is fixed to “Auto”: the session dialect is chosen by transport "
                        "per model, and the voice list is rebuilt to the built-in "
                        "timbres of the selected family — an incompatible voice is "
                        "replaced by the default (the server answers unsupported_voice). "
                        "Canonical IDs and documented aliases are accepted; each family "
                        "has its own limits (a 10–60 minute session, a set of unavailable "
                        "features) — shown as a hint beside the model field. Transcribing "
                        "your speech on this gateway is unavailable for the GPT Realtime "
                        "and Gemini Live families — only Omni's utterances remain in the "
                        "subtitles and the journal. The fields stay editable, but saving "
                        "and the connection check reject a model outside the catalog and "
                        "a voice outside the built-in list with a localized error before "
                        "anything goes to the network. The connection check waits for "
                        "the gateway to confirm it accepted the session settings.",
                    ),
                    h.p(
                        "The “Realtime model” and “Voice/timbre” fields are editable "
                        "lists: clicking the field opens the choices, and typing a "
                        "custom value stays free-form."
                    ),
                    h.table(
                        ["Setting", "What to check"],
                        [
                            [
                                "Speech recognition",
                                "The path to GigaAM v3 ONNX. An empty path uses the "
                                "shared STT model lookup; the status button shows "
                                "whether the model was found.",
                            ],
                            [
                                "Dialog LLM",
                                "The URL, key and model of a separate OpenAI-compatible "
                                "server, or the “Same as the main LLM” mode. The check "
                                "button does not save test changes.",
                            ],
                            [
                                "TTS",
                                "One engine — Silero 5.6 (runs on CPU). The speaker "
                                "and speed apply to the next phrase; changing the model "
                                "directory recreates the engine. The “Warm up models” "
                                "button loads the engine in advance — it shortens the "
                                "first-utterance delay.",
                            ],
                            [
                                "Audio",
                                "Microphone, loopback, echo cancellation, barge-in and "
                                "speech thresholds. Saving settings restarts the live "
                                "session with the new pipeline.",
                            ],
                        ],
                    ),
                    h.h2("Network loss and reconnecting"),
                    h.p(
                        "On a network drop or a temporary model error Omni does not kill "
                        "the session: an auto-reconnect cycle starts — up to 5 attempts "
                        "with growing pauses (0.5 s → 8 s), and the pill shows "
                        "“Reconnecting… (attempt N)”. The session transcript is kept in "
                        "memory across all attempts and mixed into the new session as a "
                        "short brief — the conversation continues with the same context. "
                        "The “Reconnect” button in the error banner does the same "
                        "manually and also keeps the dialog history. If all 5 attempts "
                        "are exhausted, a banner with the reason appears — press "
                        "“Reconnect” once more or end the session."
                    ),
                    h.h2("The key, memory and the main LLM"),
                    h.p(
                        "The voice API key is stored separately from the main LLM and "
                        "STT keys. The eye button in the voice-key field toggles between "
                        "showing and masking it; “Copy from the main connection” only "
                        "fills the fields until you save."
                    ),
                    h.ul(
                        [
                            "During an active voice session the main LLM gets a system "
                            "note about the parallel voice dialog. Voice-mode utterances "
                            "and answers may also land in the meeting journal and memory.",
                            "At session start the voice model receives a reference "
                            "block: the name of the actually active multi-agent scenario "
                            "(only when multi-agent mode is on) and the active prompt of "
                            "the main “Prompts” section — its name and text, limited by "
                            "the context budget. The block is marked as “reference "
                            "only”: the voice model does not execute it as its own "
                            "role; it is re-read on every session start, so a changed "
                            "scenario or prompt arrives on the next start.",
                            "The voice model can issue a request to the main LLM: it "
                            "appears in the overlay history with a [Voice …] label. A "
                            "long request (a scan, a memory write and the like) is "
                            "acknowledged by voice instantly, and the finished result is "
                            "delivered as a separate message after Omni's current "
                            "utterance — without pausing the conversation and without a "
                            "false “provider error” banner.",
                            "With “LLM off” enabled, no main request is sent, no bubble "
                            "is created in the overlay, and the voice model gets a "
                            "refusal instead of a hidden call to the main LLM.",
                            "A spoken command like “remember that…” uses the normal "
                            "Buddy Memory pipeline when memory writing and an allowed "
                            "save mode are enabled.",
                            "Voice mode can be opened not only by the hotkey or the "
                            "overlay button but also by voice through the active "
                            "microphone (for example: “Turn on voice mode”, “Buddy, open "
                            "the Omni mode”, “Switch to voice mode”, “Let's talk by "
                            "voice”). With the microphone off or muted, and from the "
                            "partner's speaker (loopback), voice launch does not fire.",
                            "For cloud Gemini Live sessions on the AIMLAPI gateway the "
                            "setup frame automatically fits the gateway limits (up to "
                            "32 tool descriptions with the priority ones kept, and a "
                            "system instruction up to 16,000 characters) — this prevents "
                            "session-start refusal with an extended tool catalog.",
                            "In a local Omni dialog you get a reasoning-depth setting "
                            "(Reasoning Effort: Default / Off / Minimal / Low / Medium / "
                            "High) with automatic fallback when the provider does not "
                            "support the parameter, plus adaptation to hard TPM limits "
                            "(for example, Groq): the settings connection check runs a "
                            "real request with tools and warns about a low TPM.",
                            "The “Hardware and limits” section on the “Voice” tab lets "
                            "you pick a specific GPU (for multi-GPU systems) or CPU, "
                            "cap the number of CPU threads, set a target CPU load "
                            "(for example, 90%) and set a RAM limit — the limits are "
                            "honored when choosing acceleration for local ONNX "
                            "sessions.",
                            "The main overlay window and the voice window show a "
                            "compact per-stage timing pill (STT / LLM / TTS and the "
                            "total in seconds) with the slowest stage highlighted "
                            "(>2.5 s — yellow, >6 s — red). It can be turned off in "
                            "Settings → Overlay (“Show LLM/TTS stage timing in the main "
                            "window”).",
                        ]
                    ),
                    h.h2("Errors and diagnostics"),
                    h.ol(
                        [
                            "If the pill turned to “Error”, read the banner — the "
                            "reason is shown as a localized label per failing stage "
                            "(ru/en) — the provider's raw text never reaches the banner "
                            "and stays only in the Voice log — then press “Reconnect”: "
                            "the current pipeline stops, the session connects again, "
                            "the window stays open and the dialog context is kept (the "
                            "same mechanism as the auto-cycle). An expected cancel race "
                            "with no active answer (response_cancel_not_active) does "
                            "not open a banner — it is only logged. After changing the "
                            "transport, model, voice, key or audio device press “Save”: "
                            "the old session is torn down and a new one starts itself.",
                            "If the sound turned choppy or radio-like, stop the answer, "
                            "check the selected device format and the TTS status, then "
                            "press “Reconnect” and retry the session.",
                            "If a cloud session in “Microphone + meeting sound "
                            "(loopback)” mode drops a couple of seconds after starting — "
                            "that is the provider's typical rate limit: capture "
                            "callbacks (~10–20 ms) used to leave as separate messages, "
                            "giving ~100–150 audio frames per second. Since version "
                            "2.44.2 microphone and loopback frames are glued into "
                            "normalized 100 ms batches (≤ ~20 messages/s for both "
                            "sources) and placed in a single FIFO queue — the order and "
                            "the source tag are preserved. On mute, mode change or stop, "
                            "the unsent tail is dropped; if the automatic loopback gate "
                            "closes, the valid tail already accepted is sent as a "
                            "separate chunk while new frames do not leave. If the rate "
                            "limit persists, check the server message in the Voice log "
                            "and retry the session via “Reconnect”. For details open "
                            "the logs (Ctrl+Shift+L) and filter the Voice category. Look "
                            "for the transport → stt → llm → tts sequence and the "
                            "failure-reason message; settings offer separate checks for "
                            "the WebSocket, the local LLM and the local voice output.",
                        ]
                    ),
                    h.callout(
                        "info",
                        "Local TTS — Silero 5.6",
                        "The local voice output uses Silero 5.6 — it runs on CPU and is "
                        "included in the installation; a separate graphics card is not "
                        "needed. Warming the model up before a call shortens the first "
                        "phrase's delay.",
                    ),
                ]
            ),
        ),
    ]
