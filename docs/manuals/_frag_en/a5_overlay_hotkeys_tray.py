"""Display, teleprompter, screen recognition, keyboard and notification area."""


def chapters(h):
    return [
        ("Overlay settings", "".join([
            h.p("Use Settings → Overlay to make answers readable over your meeting window. Start with the meeting app in its usual position. Adjust one setting, save it, and look at an actual answer rather than judging the settings window itself."),
            h.img("08-tab-overlay.png", "Overlay settings: appearance, placement and controls"),
            h.h2("Place the window"),
            h.p("Choose a corner or the centre for a predictable starting position. For a fixed arrangement on your own monitor, move the overlay by its header, resize it by an edge, select the custom position and turn on Remember window position and size. The saved size can be used with other positions; only Custom uses the saved coordinates. On a new profile remembering geometry is off."),
            h.table(["Control", "When to use it"], [
                ["Opacity", "At 1.0 the window is opaque; at 0.2 you can see much more of the application underneath. The default is 0.98. Ctrl+Shift+O cycles through opacity levels during a call."],
                ["Font, padding and answer length", "Increase the font if you read hints from a distance. The answer-length limit controls the visible bubble, not the model's output token budget. Set it to zero for no display limit."],
                ["Border and click-through", "A border helps on bright backgrounds. Click-through passes mouse clicks to the window behind Buddy; keep the Settings shortcut available so you can turn it off again."],
                ["Technical labels", "Enable the question or answer timing rows to compare audio capture, recognition and model latency. Enable voice-stage timings separately to diagnose spoken answers."],
                ["Meeting sources and stats", "Show past-meeting sources to follow a link below an answer back to the passage. Show the stats line to see session usage and the clock. Both start off in a fresh profile. Hiding sources is not a privacy setting: change memory/search permissions if the model must not read history."],
                ["Engineer mode", "Adds pause and chunk controls, speech-rate presets and the equalizer to the overlay. Leave it off if you only need conversation and answers."],
                ["Export folder", "Select a writable folder for exported transcripts and meeting reports. With no custom path Buddy uses Documents\\BrainstormBuddy; this is not the profile database."],
            ]),
            h.p("Theme and interface language preview immediately. Save the settings before closing to keep your choices. If an answer looks truncated, check the bubble length first; if the saved answer also ends early, check the LLM response cap and provider limits."),
            h.callout("warn", "Check what you share", "Opacity is not capture protection. The header camera controls whether the overlay may appear in a screenshot. Test the sharing preview with non-sensitive text in the meeting app you actually use; a camera pointed at the monitor still sees the display."),
        ])),
        ("Karaoke: a separate teleprompter", "".join([
            h.p("Use Karaoke when you want the next answer in a narrow strip rather than the whole chat. It has its own size, opacity, content and capture settings. Showing or hiding it does not pause the conversation."),
            h.img("17-tab-karaoke.png", "Karaoke settings: strip placement, text, colours and filters"),
            h.ol([
                "Open Settings → Karaoke. Choose an edge of the screen. Bottom or Top makes a horizontal strip; Left or Right leaves space beside a presentation.",
                "Set width and height as percentages of the screen. Height zero sizes the strip to the text. With a fixed height, choose whether a short feed starts at the top or bottom. Use the margin to leave room for meeting controls.",
                "Select which lines to show. The initial selection is assistant answers only. Turn on the other participant's questions or your microphone lines if you also want a rolling transcript.",
                "Use Preview with sample lines; it works even if the live strip is off. Save and toggle the strip with Ctrl+Shift+K. Listen for the reply and check that its newest line stays in view.",
            ]),
            h.img("18-karaoke-live.png", "The live feed: new text stands out while earlier lines fade"),
            h.h2("Make a long answer readable"),
            h.p("Enable wrapping, increase visible lines or reduce the font before making the strip wider. The history-line limit controls how many earlier utterances appear above the current one. The newest line has its own marker; the other participant's questions can use a separate colour. Fading and the age colour gradient are independent. Increase minimum history opacity or disable fading if older answers disappear too soon."),
            h.p("For text without a rectangle, clear the background-strip option and try the text shadow against both light and dark slides. Background opacity affects the panel behind the letters; window opacity affects the text as well. Click-through lets you use controls underneath. Capture exclusion asks Windows not to share the strip; check it separately from the main overlay."),
        ])),
        ("Screen recognition (OCR)", "".join([
            h.p("OCR reads text shown on a selected monitor. Use it for a question on a shared slide that nobody has read aloud. Unlike a vision-model request, recognition can run on the PC and show the text without asking a model."),
            h.img("19-tab-ocr.png", "Screen recognition: monitor, engine, repeat filters and one-off check"),
            h.h2("Read one screen first"),
            h.ol([
                "Open Settings → Screen recognition. Select the monitor showing the slide. Choose built-in Tesseract or Windows OCR; the latter needs the relevant Windows language pack. Both use the CPU.",
                "For a local preview, clear Answer automatically via LLM. Display the text and choose Recognize now (default Ctrl+Shift+N). Read the result and check that it came from the correct monitor. The first pass may take longer while the engine loads.",
                "To get an answer, enable automatic answers and check that the main LLM is not paused. Run recognition again. Recognized questions sent to the model appear in the meeting journal with a screen tag; the answer appears in the overlay.",
            ]),
            h.h2("Watch a changing screen"),
            h.p("Enable screen recognition and the separate automatic-watch option. Both are off at first. A shorter poll interval detects changes sooner but uses more CPU. The minimum text length filters short fragments. The change threshold and post-question pause reduce repeat questions when a slide stays visible or you scroll back. The watcher waits for stable text; it need not answer every new line."),
            h.p("Ctrl+Shift+X toggles the OCR feature. The manual shortcut still works with automatic watching off. Consecutive manual requests can queue. If no answer appears, first look at Recognize now: an empty result points to monitor, contrast, language or engine; readable text with no reply points to detection filters, the auto-answer switch or the LLM. The optional indicator distinguishes waiting, recognizing, sending and error. Use Diagnostics for stage timings."),
            h.callout("warn", "Only watch a screen you may process", "Close private messages before starting OCR. If automatic answers use a cloud service, recognized screen text can leave the PC. Disabling automatic watching does not cancel a one-off request that you explicitly make."),
        ])),
        ("Hotkeys", "".join([
            h.p("Global shortcuts work while Buddy is running even if the meeting app has focus. Open Settings → Hotkeys to see the assignments in your own profile. The table lists factory values; Windows or another application may already own a combination."),
            h.img("09-tab-hotkeys.png", "Hotkey settings: action labels and editable key combinations"),
            h.table(["Default", "Action and effect"], [
                ["Ctrl+Shift+H", "Show or hide the main overlay; audio capture continues."],
                ["Ctrl+Shift+O", "Cycle main-overlay opacity without opening Settings."],
                ["Ctrl+Shift+S", "Open Settings or bring it to the front."],
                ["Ctrl+Shift+P", "Pause or resume audio capture. Use this rather than hiding the window to stop listening."],
                ["Ctrl+Shift+K", "Toggle the separate Karaoke strip."],
                ["Ctrl+Shift+X / Ctrl+Shift+N", "Toggle screen OCR / perform one recognition pass now."],
                ["Ctrl+Shift+T", "Restore the notification-area icon if you hid it."],
                ["Ctrl+Shift+M / Ctrl+Shift+G", "Open Ask Memory / toggle the meeting's memory mode."],
                ["Ctrl+Shift+V", "Show or hide the voice window. Hiding a live session does not end it."],
            ]),
            h.p("Additional built-in shortcuts include Ctrl+Shift+L for the live log, Ctrl+Shift+Y for pausing model requests while recognition continues, and Ctrl+Shift+C for temporarily allowing overlay capture. Within a transcript, Ctrl+F searches the open meeting; it is not a global hotkey."),
            h.h2("Change an assignment or recover from a conflict"),
            h.ol([
                "Find the action in Hotkeys. Enter modifiers joined with + and a key, for example Ctrl+Alt+H. Supported choices include Ctrl, Shift, Alt and Win with a letter, digit, F1–F12, Space, Tab or Esc.",
                "Save. Exit Buddy from the tray and reopen it to register the shortcuts. Test outside Settings with no sensitive content on screen.",
                "If registration fails, use the tray to open Settings and assign a different combination; two programs cannot own the same global shortcut. The registration results in the application log identify the action that failed.",
            ]),
        ])),
        ("The notification-area icon", "".join([
            h.p("Look for BrainstormBuddy beside the Windows clock. If it is not visible, expand the hidden icons. Double-click the icon to bring the overlay back. Right-click to open the tray menu."),
            h.img("16-tray-menu.png", "The tray menu gives access to the overlay, capture, windows and Exit", "medium"),
            h.table(["What you want", "Use"], [
                ["Dismiss hints but keep the session", "Hide overlay. To return, choose Show overlay or press Ctrl+Shift+H. Minimize normally sends the overlay to the tray, or to the taskbar while the camera mode is on."],
                ["Stop recording for a private conversation", "Pause audio capture. Pausing only LLM requests leaves transcription running. Check the state before the next call; pause and mute choices can survive a restart."],
                ["Recover other windows", "Open Settings, the live log, Memory Center or Voice mode from the menu. Showing the hidden Voice window returns to its live session; to end it, use End voice session in that window."],
                ["Clear the visible conversation", "Clear history clears the overlay list. It is not a profile reset. Manage stored meetings and facts separately in History and Memory Center."],
                ["Stop Buddy", "Choose Exit. The icon disappears and global hotkeys no longer respond. Closing or hiding just one window is not Exit."],
            ]),
            h.p("If the icon was hidden in Overlay settings, press Ctrl+Shift+T to restore it, or open Settings with Ctrl+Shift+S. Before assuming the process has stopped, check audio/voice status rather than relying on window visibility."),
        ])),
    ]
