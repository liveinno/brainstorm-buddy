"""Transcribe recordings and keep, summarize or extract the results."""


def chapters(h):
    return [
        ("Transcribing audio and video files", "".join([
            h.p("Use file transcription for an existing recording rather than playing it back into a live meeting. Each file gets its own timestamped transcript, optional meeting minutes and entry in the transcription history. GigaAM and Whisper process the recording locally; an external STT engine sends its audio to the configured server."),
            h.h2("From a recording to a transcript"),
            h.img("14-file-transcription.png", "File transcription: history, queue, engine and result cards"),
            h.ol([
                "Open Settings → File transcription → Open file transcription. Alternatively start BrainstormBuddy.exe --file-transcription. If the window is already open, the command brings it forward.",
                "Choose Select files and select one or more recordings. Select GigaAM for fast Russian recognition, Whisper for mixed speech and punctuation, or the external server if this material may leave the PC. The hardware selector applies to local file processing, not to live recognition.",
                "Click Transcribe. The header identifies the current file and its place in the queue. Watch each card move from queued to processing and then to ready or error. The files run one after another; multiple cards do not start multiple models.",
                "Read the TRANSCRIPT block on the completed card. The times locate utterances in the original recording. ‘No speech recognized’ means no usable speech was returned, not that the text simply failed to display.",
            ]),
            h.p("Cancel stops the queue; the interrupted and unstarted files can be processed later. A failure on one file is reported on its card and does not by itself invalidate completed transcripts. If a recording contains several tracks, first make sure the file you selected actually contains the voices you expect."),
            h.h2("Choose the engine and playback format"),
            h.table(["Choice", "What to look for"], [
                ["CPU / GPU / Auto", "Use Auto first; compare explicit hardware for a long recording if needed. Check the actual adapter after disconnecting an external GPU. Settings for file transcription do not change your live meeting device."],
                ["Audio and video", "Common recordings include WAV, MP3, M4A, MP4, MOV, AVI and AAC. A video must contain an audio track. Recognition quality and decode support are separate issues."],
                ["WebM, MKV, Ogg, Opus or FLAC", "If the window reports that ffmpeg is missing, install the optional bundled component or use the download offered in the window. A manual installation must put ffmpeg.exe in the profile's ffmpeg folder or on PATH."],
            ]),
            h.h2("Copy, export or extract facts"),
            h.p("Each result block has its own Copy all and save-as-text controls. Choose the transcript block for verbatim speech or the summary block for minutes. The suggested filenames end in _transcript.txt and _summary.txt respectively. Drag the divider between the two panes if you need more reading space."),
            h.p("To keep decisions or promises in Buddy Memory, choose Extract to memory. Enter a rule such as ‘Only agreed deadlines, with the person responsible’, review the candidates and save only the checked items. Extraction needs a working model and enabled memory; it is not the same as saving a text file."),
            h.h2("Generate meeting minutes"),
            h.p("After the transcript is ready, choose Generate summary. The configured LLM receives the transcript with time references. For a long recording Buddy processes parts and then combines their notes; wait for the final synthesis rather than copying an intermediate part. Check people, dates and decisions against the transcript before distributing the minutes. If the model is unavailable the local transcript remains usable."),
            h.h2("Reopen a previous result"),
            h.p("Select the filename and date from History. If the original was moved, the saved text can still be opened, but processing the old path again will not work. Select the file at its new location if you need a new transcript. Use the history entry's context menu to remove its result. The ordinary profile stores transcription history in %APPDATA%\\BrainstormBuddy\\transcriptions."),
            h.callout("info", "When a card shows an error", "Read that card's message first. Missing ffmpeg concerns decoding; missing model concerns recognition; a failed AI summary concerns the chat provider. Ctrl+Shift+L opens the log. Do not send the recording to support merely to report a missing component."),
        ])),
        ("File transcription in Settings", "".join([
            h.p("This settings page is the entry point to the transcription window. You do not have to start a live call or change the overlay's microphone to transcribe a recording."),
            h.img("06-tab-file.png", "The settings page used to open the separate file transcription window"),
            h.table(["To change…", "Use…"], [
                ["Recordings in the queue, file recognition engine or file GPU", "Open file transcription; make the selection above the file cards before starting the queue."],
                ["STT server address, model, key or compatibility", "Speech recognition (STT) in Settings. Save and check the server with a sample."],
                ["Provider that writes minutes", "The main API/LLM settings. Switching the file recognizer does not switch the model used for the summary."],
                ["Which claims become memory", "Extract to memory on the completed transcript. Review individual facts before accepting them."],
            ]),
            h.p("To check a setup with minimal disclosure, transcribe a short non-confidential recording locally and inspect its timestamps. Generate a summary only after you are satisfied with both the transcript and the selected LLM destination."),
        ])),
    ]
