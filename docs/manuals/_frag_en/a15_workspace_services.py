# -*- coding: utf-8 -*-
"""English user guide chapter: workspace services - the "Voice mode (Omni)"
settings tab, "Telegram", "Schedules", "Storage" and "Password vault"."""


def chapters(h):
    return [
        ("Voice, Telegram, schedules, storage and vault", "".join([
            h.p("The lower part of the Settings menu holds Buddy's background "
                "services: the Omni voice mode, the Telegram bot, scheduled "
                "jobs, disk-usage control and the password vault for sites."),

            h.h2("Voice mode (Omni) - settings"),
            h.img("57-tab-voice.png",
                  "The Voice mode (Omni) tab: transport, gateway, key and model",
                  "wide"),
            h.p("The Omni voice window itself is described in its own chapter - "
                "this section covers only the Settings tab. The key choice is "
                "the transport:"),
            h.ul([
                "\"Cloud: Omni (WebSocket realtime)\" - a live conversation "
                "through a voice gateway (default).",
                "\"Local cascade (STT + LLM + TTS)\" - a chain of your local "
                "engines: speech becomes text, the main model answers and a "
                "local TTS speaks the reply.",
            ]),
            h.p("For the cloud transport set the voice gateway base URL and a "
                "separate voice-mode API key - it is stored apart and never "
                "overwrites the main LLM or STT keys. \"Copy from the main "
                "connection\" fills the fields with the main LLM address and "
                "key (until you save), and \"Test voice WebSocket\" checks the "
                "connection with a 15-second timeout."),
            h.p("\"Protocol\" defaults to \"Auto\" - Buddy picks the session "
                "dialect from the model and URL (OpenAI Realtime, Gemini Live "
                "and others). The \"Realtime model\" field accepts free input; "
                "on the api.aimlapi.com gateway five catalog realtime models "
                "are available (GPT Realtime 2.1 and 2.1 Mini, Grok Voice "
                "Think Fast 2.0, GPT-Live, Gemini 3.8 Live), and the voice "
                "list only shows timbres of the selected family - a voice "
                "from another family is rejected (unsupported_voice). The "
                "\"RUB/USD rate\" sets the reference rate for the spend "
                "counter in the Omni window."),
            h.p("Further down the tab: \"Context and delegation\" (sliding "
                "context budget in tokens; delegation to the main LLM - "
                "strict, balanced or custom with its own system instruction "
                "that can be reset to the preset; the \"Agent prompts\" "
                "button opens the right section), startup memory (how many "
                "active facts and recent meetings to load when the window "
                "opens, auto-summary after a meeting) and the \"Audio\" "
                "block: a separate Omni microphone, hearing \"my microphone "
                "only\" or \"microphone + meeting audio (loopback)\" with a "
                "self-hearing gate, voice barge-in (RMS threshold and minimum "
                "speech duration), Windows system echo cancellation (Voice "
                "Capture DSP), live subtitles, stealth during screen capture, "
                "window opacity, 3D head color theme and starting the session "
                "muted."),

            h.h2("Telegram bot"),
            h.img("58-tab-telegram.png",
                  "The Telegram tab: bot token, admin whitelist, voice engine",
                  "wide"),
            h.p("Buddy can work as your personal Telegram bot: it answers "
                "questions with the same agent, parses forwarded voice "
                "messages and files, and delivers scheduled-job results."),
            h.ul([
                "\"Enable Telegram bot\" + \"Autostart when Buddy starts\" - "
                "the bot comes up with the app.",
                "\"Bot token\" - a 123456:ABC... string from @BotFather; the "
                "field is masked, the eye reveals it.",
                "\"Admin IDs\" - numeric Telegram user_ids, comma separated "
                "(find yours via @userinfobot). Only they may command Buddy; "
                "empty means the bot answers nobody. The whitelist protects "
                "the PC from strangers' commands.",
                "\"Voice recognition engine\" - built-in GigaAM (offline), "
                "local Whisper or external STT.",
                "\"Automatically parse forwarded voice messages...\" and "
                "\"Sync the conversation with Buddy's main chat\" - "
                "forwarded voice becomes a ready answer, and the bot chat is "
                "visible in the main window.",
                "\"Allow Buddy to send photos, audio, video and documents\" "
                "- outbound attachments from the bot.",
                "\"Message markup\" - Rich (quotes, spoilers, HTML "
                "fallback), HTML, MarkdownV2 or plain text.",
            ]),
            h.p("\"Test the bot\" validates the token and shows the bot name. "
                "The \"Bot status\" card reports state, @username, the "
                "processed-message counter, last activity and last error; "
                "the bot can be stopped or started with buttons. The \"Bot "
                "commands\" cheat sheet lists /status (Buddy status), "
                "/screen (screenshot), /windows (window list), /new (new "
                "chat); plain text asks the agent, a photo asks about the "
                "image, files and voice messages get transcribed and answered."),

            h.h2("Schedules"),
            h.img("59-tab-routines.png",
                  "The Schedules tab: the built-in Morning brief and the job editor",
                  "wide"),
            h.p("Buddy's scheduled background jobs. The built-in \"Morning "
                "brief\" (daily at 06:00) cannot be deleted - only disabled; "
                "your own jobs are created with \"New job\". Every run posts "
                "its result to a thread of the target Space and into memory."),
            h.p("The job editor holds: name, type (built-in or custom), the "
                "\"Enabled\" switch, and the schedule - daily at a set time, "
                "every N minutes (5 to 1440) or on selected weekdays (quick "
                "picks \"Weekdays\"/\"Weekends\"); \"Catch up today's missed "
                "run\" executes the job after the PC wakes if it was skipped "
                "(at most once a day)."),
            h.p("\"Target Space\" chooses where the result is written (a "
                "space or the common chat), \"Delivery channel\" - Buddy "
                "only, Buddy + Telegram or Telegram only. \"Job prompt\" is "
                "what to do; for the brief it adds focus hints to the "
                "summary. \"Allowed tools\" limit what the job may call "
                "(\"Allow all\" ticks the whole list); \"Step limit\" and "
                "\"Timeout, sec\" bound the run. \"Item deduplication\" helps "
                "monitors: a digest of \"one line - one item - [name](URL)\" "
                "does not resend items already delivered."),
            h.p("The \"Run log\" shows the selected job's history with the "
                "trigger kind (scheduled, manual, catch-up) and the full "
                "result text; the \"No new items\" status means a "
                "deduplicated monitor found nothing fresh."),

            h.h2("Storage"),
            h.img("60-tab-storage.png",
                  "The Storage tab: data categories, sizes and cleanup",
                  "wide"),
            h.p("Shows what occupies the data folder: incoming files and "
                "voice messages from Telegram, chat attachments, meeting "
                "transcripts and journals, technical logs, screenshots and "
                "OCR artifacts, memory.db, local models and backups."),
            h.p("After a scan each category is a row with its path, file "
                "count and size. Some categories are marked \"Protected\" - "
                "memory.db, models and other data whose loss would break "
                "memory or offline mode are never cleaned. \"Clean\" removes "
                "one category after confirmation, \"Clean all safe data\" "
                "cleans every cleanable category at once; config.json, "
                "memory.db, models, meetings and attachments are preserved. "
                "\"Open data folder\" opens the profile directory, "
                "\"Refresh\" rescans the sizes."),

            h.h2("Password vault"),
            h.img("61-tab-vault.png",
                  "The Password vault tab: the saved site logins list",
                  "wide"),
            h.p("The vault stores site logins and passwords. Passwords are "
                "encrypted with Windows DPAPI for the current user and are "
                "never passed to the model. The agent cannot read secrets: "
                "the vault_autofill tool, through the Buddy Browser Relay "
                "extension, fills login and password only on a page of the "
                "matching domain."),
            h.p("\"Add\" creates an entry (site, login, password); \"Edit\" "
                "and \"Delete\" act on the selected row."),
        ])),
    ]
