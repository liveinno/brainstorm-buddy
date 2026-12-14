"""A local STDIO connection, from the Buddy wizard to a verifiable source in Codex."""


def chapters(h):
    return [("Connecting BrainstormBuddy to Codex", "".join([
        h.p("In this example Codex is the client and Buddy supplies the meeting tools. Run both under your Windows account. The host talks to Buddy locally; a client using a cloud model may still send the retrieved content to its provider. Use a meeting you are allowed to share."),
        h.h2("1. Create a read-only connection in Buddy"),
        h.img("46-buddy-mcp-tab.png", "Open the incoming-agent wizard, not the outgoing-server wizard"),
        h.ol([
            "Open Settings → MCP → Connect AI agent. Choose Other agent and On this computer.",
            "Select the smallest scope that contains the test meeting. Enable reading; add access to memory only if you plan to search facts. Leave add, modify and delete off for this example.",
            "Give the connection a recognizable name, such as Codex. Expand Advanced. Keep the generated command and its argument available. The argument is a path to your token file, not the token text.",
            "Finish the connection and save. A card waiting for an agent is expected until a real request arrives. Leave Buddy running.",
        ]),
        h.h2("2. Add the local server to the client"),
        h.p("Open Codex settings and locate MCP servers (under Plugins in the illustrated client). Choose Add MCP server. Client labels can vary by version; the transport and fields below are the important part."),
        h.table(["Field", "Value"], [
            ["Name", "Any local name you can recognize, for example brainstorm-buddy."],
            ["Transport", "STDIO. The client starts the local host; this is not an HTTP URL."],
            ["Command", "The full path to the installed BrainstormBuddy.McpHost.exe shown in your Buddy wizard. Another user's path or an old build directory may no longer exist."],
            ["Argument", "The token-file argument from the same wizard. Keep it separate from the program path. Never substitute a token copied from a different account."],
        ]),
        h.p("Save, enable the server and refresh MCP or start a new chat. The presence of an enabled row in the client alone does not prove it can read your meeting."),
        h.h2("3. Check with a real, permitted request"),
        h.ol([
            "Ask the client to call buddy_status. Check for Buddy's response and version. The incoming card in Buddy now shows authorized activity.",
            "Use buddy_list_meetings to list a page of meetings in scope. Ask for another page if necessary. Search for a known phrase with buddy_search.",
            "Ask the client to open the source identifier from that result with buddy_read_source. Compare the passage with the original. A list of tools is not evidence that this read was granted.",
        ]),
        h.p("If you deliberately want write access, grant it separately. buddy_add_fact returns a fact identifier; buddy_update_fact uses that identifier to edit it. buddy_delete_fact also needs the delete permission and a local confirmation card. Decline a deletion you did not request. None of these writes is needed to test a reporting connection."),
        h.h2("4. Diagnose and disconnect"),
        h.p("No tools after refresh? Check that Buddy is running and the client enabled the server. A host that will not start usually calls for checking the command path; a rejected credential calls for checking the token-file argument or replacing the grant. A successful status request followed by an empty meeting list may instead mean that no meetings are in scope."),
        h.p("Open Log on the MCP page and follow the request ID through mcp.log and mcphost.log. To stop access, revoke the named connection in Buddy and confirm. Removing only the client row is not revocation. An old token cannot be restored: if access is needed later, issue a fresh connection and update Codex."),
    ]))]
