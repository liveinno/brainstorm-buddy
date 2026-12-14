"""Connect a language model and control what it sees and how it answers."""


def chapters(h):
    return [
        ("API: connecting a language model", "".join([
            h.p("Configure the service that answers questions on the API page. This is not the speech recognizer: you can have an accurate offline transcript and no answers if the chat service is unavailable. A cloud chat service receives the text and other context included in the request; configuring a local speech engine does not keep that text on the PC."),
            h.img("03-tab-api.png", "API settings: provider profile, base address, model and connection check"),
            h.h2("Connect a provider"),
            h.ol([
                "Open Settings (Ctrl+Shift+S) and select API. Choose a provider from the list. A profile supplies its base URL, protocol, authentication scheme and model suggestions. Check the privacy note beneath the selection.",
                "For a cloud service, get an API key from your own provider account and enter it in the key field. A chat website subscription is not necessarily an API subscription. Use the visibility control before sharing your screen. Do not send a key in the chat or in a support screenshot.",
                "Choose a Chat Model that your account can use. Refresh the model list if offered; if the provider does not implement model listing, enter the exact model ID yourself. A display name or a model ID from a different gateway may not work.",
                "Select Check connection. Read the results for the URL, authentication, models and chat stages, not just the first check. Save, go back to the overlay and send a short text question. A reply here checks the model without depending on a microphone.",
            ]),
            h.table(["Profile examples", "Base URL / authentication", "What to check"], [
                ["OpenCode Go", "https://opencode.ai/zen/go/v1 · provider key", "Use a model available on the Go plan. Do not add a second provider prefix to the model ID."],
                ["OpenRouter / Groq", "https://openrouter.ai/api/v1 or https://api.groq.com/openai/v1 · provider key", "Model availability and rate limits depend on the account. Refresh the live list before changing models."],
                ["OpenAI / NVIDIA NIM", "https://api.openai.com/v1 or https://integrate.api.nvidia.com/v1 · provider key", "The key, model ID and endpoint must belong to the same service."],
                ["Local servers", "For example, LM Studio at http://localhost:1234/v1", "Start the local server and load a chat model there first. Buddy is the client, not the model server."],
                ["Custom", "Your gateway's base URL, protocol and authentication", "Use when the built-in profile does not match your server. Confirm who can receive requests at this address."],
            ]),
            h.h2("Discover accounts already configured on this PC"),
            h.p("In local provider discovery, select Scan. Results appear as each source is checked: local model servers, supported CLI clients and API credentials supplied by the environment. Found means usable credentials or a service were detected; Not supported means the client may be installed but Buddy cannot use its protocol. Scan alone does not select a provider."),
            h.p("Select Connect only on the row you intend to use. Buddy creates or selects the profile and fills in the connection details. Use Models and Apply model to change the model for subsequent chat and summary requests. For a failed discovery, read the row details or the log (Ctrl+Shift+L); manual entry remains available."),
            h.h2("Add a private gateway or a second profile"),
            h.p("Use + to add a profile or duplicate a working one. Give it a distinct name and the base address, without a trailing /chat/completions or /responses. Match the protocol to the service: OpenAI chat completions, OpenAI responses or Anthropic messages. Select Bearer, x-api-key or no key as required. Set any required extra headers and model suggestions. Save the profile, select it and check the connection. Delete removes a user profile, not the account at the provider."),
            h.p("For chat completions, use the provider's reasoning setting unless you have a reason to change it. A low effort can shorten response time; a higher effort can use more time and tokens. If a gateway rejects the optional field, select the option that omits it. Check for an overriding effort selection before changing a custom profile."),
            h.h2("Interpret a failed connection check"),
            h.table(["Result", "What to do"], [
                ["No connection / invalid URL", "Check the scheme, port and version prefix. For a local server verify that it is running; for a network service check connectivity."],
                ["401 / 403", "Check the key, authentication scheme and access to this model. Do not paste the key into a problem report."],
                ["402 / 429", "Check balance or quota. For a rate limit, wait; increase the interval between requests if the account has a low request rate."],
                ["404 / model list unavailable", "Compare the base address and model ID with the provider's settings. A missing list alone does not prove a manually entered model cannot answer."],
                ["A stage was skipped", "Some protocols have no chat-completions probe. Check the explanatory note and try an ordinary text question after saving."],
            ]),
        ])),
        ("Prompts and answer settings", "".join([
            h.p("The API profile selects the model; the active prompt tells the model how to do its work. Use the prompt settings to change the role, tone and output format. Switching a prompt is not a change of provider or a grant of tool access."),
            h.img("04b-tab-prompts.png", "The Prompts tab: preset list and system-prompt editor"),
            h.h2("Pick a role before the call"),
            h.p("Choose a preset for the task: interview answers in the first person, meeting analysis, brainstorming, minutes with owners and dates, sales objections, translation, technical consulting or lecture notes. For example, use meeting minutes for a decision log; use translation if you want a second-language rendering rather than an answer to each speaker. The selector in the overlay changes the active prompt during a session."),
            h.h2("Create and keep your own prompt"),
            h.ol([
                "Select an existing preset as a starting point or create a new blank preset. Give the new preset a name that tells you when to use it.",
                "In the editor, specify the role, desired length and evidence. For example: ‘Record each decision with an owner and due date. Write “not given” if they were not stated.’ Keep private material out of a prompt sent to a cloud model.",
                "Choose Save as new under your own name to retain the original. Reusing an existing name updates that preset. Save the settings, select the new prompt in the overlay and ask one representative question.",
            ]),
            h.p("Prompts can distinguish participants' playback audio, your microphone and typed input (marked [secret] in the conversation). The typed-input label describes the source; it does not make a question private from the selected model. If the two audio sources were attributed incorrectly, fix Audio before changing a prompt."),
            h.h2("History, length and streaming"),
            h.table(["Setting", "Effect and trade-off"], [
                ["Combine speaker and microphone input", "Include both channels in one request or keep them as separately labelled material. Separate labels are useful when it matters who asked a question."],
                ["Chat history size", "Controls recent conversation context passed to the model. Shorter history costs fewer tokens but may lose earlier details. It does not trim the saved meeting transcript."],
                ["Maximum response tokens", "Caps one model response, including reasoning on some services. An early stop or a successful HTTP response without visible text can mean the limit was spent on reasoning. Also check the provider's own limit."],
                ["Streaming", "Displays the reply as it arrives. If the provider does not stream, the reply can arrive as one block. Try disabling streaming if your gateway mishandles streamed responses."],
            ]),
            h.p("Do not confuse the response cap with the agent's total budget across tool calls, or the character limit for showing a bubble on the overlay. Changing a display setting does not buy the model more tokens. For a context-length error shorten the history or reduce attached context; for a quota error check the provider account."),
            h.h2("When a prompt appears to have no effect"),
            h.p("Check the selected prompt in the overlay, whether a multi-agent scenario is active, and whether the question was sent to the main chat or Voice. The spoken assistant has its own prompt in prompt settings. Open Diagnostics for the current session's model calls; compare the selected model and role before editing the preset again."),
        ])),
    ]
