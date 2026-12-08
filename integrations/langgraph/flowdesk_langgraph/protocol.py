"""Message types of FlowDesk's WebSocket protocol (FlowDesk.Contracts.AgentSocketProtocol).
Frames are JSON objects in camelCase with a `type` field; enums are camelCase strings."""

# FlowDesk -> server
HELLO = "hello"
STATUS = "status"
PROGRESS = "task.progress"
INPUT_REQUEST = "task.input_request"
RESULT = "task.result"

# server -> FlowDesk
START = "task.start"
CANCEL = "task.cancel"
REPLY = "task.reply"

# internal: asks the process holding the socket to close it (after unpairing)
SERVER_CLOSE = "server.close"

# enum values
OUTCOME_SUCCEEDED = "succeeded"
OUTCOME_FAILED = "failed"
OUTCOME_CANCELLED = "cancelled"
OUTCOME_INTERRUPTED = "interruptedByUser"
OUTCOME_REJECTED = "rejected"

KIND_APPROVAL = "approval"
KIND_QUESTION = "question"

REPLY_APPROVED = "approved"
REPLY_REJECTED = "rejected"
REPLY_ANSWERED = "answered"
REPLY_DISMISSED = "dismissed"
