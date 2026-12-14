"""English user guide fragment: images in the chat — paste, limits, viewer,
and how Buddy checks whether the selected model accepts pictures."""


def chapters(h):
    return [
        ("Images in the chat", "".join([
            h.p("You can paste pictures into the “Secret message” field on the overlay "
                "and ask the model about them — for example, “what is in this screenshot” "
                "or “translate the text in this frame”. The image is sent to the model "
                "as a picture (for vision models), not as recognized text."),

            h.h2("How to insert a picture"),
            h.ul([
                "Ctrl+V pastes an image from the clipboard directly into the input field.",
                "Right-click the field → “Insert image” (the same thing).",
                "Works both for an image file and for a screenshot in the clipboard "
                "(a clipboard bitmap is converted to PNG automatically).",
            ]),
            h.p("In Telegram open the image and choose “Copy Image”. "
                "Switch to the Buddy input field and press Ctrl+V. The thumbnail "
                "must appear before you send; after sending it shows inside "
                "your message. Clicking the thumbnail opens the viewer."),
            h.p("While an unsaved draft exists, inserted pictures appear as a strip "
                "of thumbnails above the input field. Limits: up to 4 images per "
                "message, an original up to 25 MiB, the whole draft up to 100 MiB; "
                "formats: PNG, JPEG, BMP."),

            h.h2("Viewing and managing"),
            h.ul([
                "Clicking a thumbnail (in the draft, in a chat bubble or in history) "
                "opens the shared viewer: “Fit”, “100%”, zoom controls, arrows to move "
                "between the message's pictures, Esc or the close button to exit.",
                "The viewer window opens centered and sizes itself to the picture "
                "— compact, up to 800×600 pixels: a photo does not open in a huge "
                "empty frame and does not cover the controls. You can stretch it "
                "manually by the edges.",
                "In an answer bubble, pictures render as tiles up to 320×240, in "
                "up to two columns.",
                "Right-click a picture for “Save as…” and “Copy image”.",
                "Originals are stored in attachments\\images\\img-<GUID>\\ — the "
                "image survives a restart and opens from history.",
            ]),

            h.h2("Does the model accept images"),
            h.p("Buddy checks whether the selected model can take images. "
                "The service caches the answer per “provider + address + model” "
                "combination and lets you run a probe with a synthetic picture; "
                "changing the API key clears the cache. If the model does not "
                "accept images, Buddy says so honestly instead of dropping "
                "the request."),

            h.callout("info", "A picture together with tools",
                      "If MCP tools are connected to the chat, the model can both "
                      "look at the picture and call a tool in one answer — the "
                      "image is not lost along the exchange."),
        ])),
    ]
