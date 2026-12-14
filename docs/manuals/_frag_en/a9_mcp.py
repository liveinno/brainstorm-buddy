"""Incoming agent access and outgoing tool servers."""


def chapters(h):
    return [("Connecting agents and tools (MCP)", "".join([
        h.p("There are two different jobs on Settings → MCP. If another assistant should read a meeting in Buddy, create an incoming connection. If Buddy should ask a tool in another service, add an outgoing server. Setting up one direction does not enable the other."),
        h.img("30-tab-mcp.png", "MCP settings: incoming agent connections and outgoing tool servers"),
        h.h2("Give an agent access to Buddy"),
        h.ol([
            "Choose Connect AI agent. Select the client or Other agent. Choose On this computer for a compatible local client; a local connection needs no public address.",
            "On the access page, select which projects or meetings the client may see. Restrict the scope to the data needed for this task. Grant read access for search and reading; enable access to memory only if the agent needs it.",
            "Name the connection so you can identify and revoke it later. Advanced shows the host command and the token-file argument to give the client. Use the installed host path from your own wizard, not a temporary extraction folder. For supported clients the wizard offers to write the configuration.",
            "Finish the wizard, save the settings and start or refresh the MCP client. A saved configuration is not proof of a connection. Make an authorized request, then check the card for last activity.",
        ]),
        h.table(["Permission", "What changes"], [
            ["Read", "The agent can search and read supported sources within the granted scope. Read does not imply write."],
            ["Add facts", "The agent may store a new fact without needing a separate right to browse existing data. A repeat of the same fact need not create a second copy."],
            ["Modify", "The agent may update a fact by its identifier. Do not grant this to an agent that only prepares reports."],
            ["Delete", "A deletion also needs your approval on the Buddy overlay. Refusal, cancellation or the five-minute timeout leaves the fact in place. An approved agent deletion marks it deleted."],
        ]),
        h.p("Clearing every permission does not grant a default set. A client can have a connection and still be unable to read or change anything. Token files are protected for the Windows account. Do not attach one to a support message or paste its contents into a prompt."),
        h.h2("A client on another computer"),
        h.p("Choose the cloud route only if you intend to expose an incoming endpoint. The wizard can use Tailscale Funnel when installed and available; otherwise it asks for an HTTPS address from a tunnel you control. A URL by itself does not set up forwarding. Review scope and permissions before sharing the connection with a remote agent. To withdraw access, revoke the connection in Buddy and disable a tunnel you no longer need."),
        h.h2("Let Buddy use an external service"),
        h.ol([
            "Choose Add tools. For a local server use the command and arguments supplied by its publisher; for a remote server enter its supported HTTP endpoint. Do not launch a command supplied by an unverified chat message.",
            "If authentication is required, enter the service token in the wizard's token field. A saved secret can be kept when editing; do not put it in the server name or prompt. Select only the capabilities the task needs.",
            "Use the connection check. A 401 indicates a missing or rejected credential; a 403 means the credential does not grant the requested access. For a timeout, check the endpoint or local process before changing permissions.",
            "Save, then ask a concrete question, such as the status of a ticket you may read. If an approval card opens, compare the server, tool and arguments with your request. Approve only the intended operation or decline it.",
        ]),
        h.p("The model chooses among the available tools; it may also answer without calling one. Ask-each and allow policies control ordinary calls, not whether a server is available. A denial, narrower space rules, or a required confirmation still applies. A budget or time limit can stop a multi-step answer before the task is finished."),
        h.h2("Inspect or revoke a connection"),
        h.p("Check MCP shows the configured channel, scope and available tools. Open the log folder from MCP settings. Match the request ID in mcp.log (Buddy) with mcphost.log (the local host) to distinguish a handshake failure from a permission refusal, timeout or cancellation. Copy instructions for AI supplies the supported operations and paging rules, not a new grant. Remove credentials and meeting text before sharing diagnostic material."),
        h.p("Revoke on the incoming card asks you to confirm which connection to remove. Cancelling leaves it intact. After confirmation the old token no longer works; to reconnect, create a new grant and update the client. For a local Codex walkthrough, use the next chapter."),
    ]))]
