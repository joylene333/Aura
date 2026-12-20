"""Message types of FlowDesk's WebSocket protocol (FlowDesk.Contracts.AgentSocketProtocol).
Frames are JSON objects in camelCase with a `type` field; enums are camelCase strings."""

# FlowDesk -> server
HELLO = "hello"
STATUS = "status"
PROGRESS = "task.progress"
INPUT_REQUEST = "task.input_request"
RESULT = "task.result"
SEARCH_RESULT = "search.result"
ROUTINE_RESULT = "routine.result"
ROUTINE_PROGRESS = "routine.progress"

# server -> FlowDesk
START = "task.start"
CANCEL = "task.cancel"
REPLY = "task.reply"
SEARCH_START = "search.start"
ROUTINE_START = "routine.start"
ROUTINE_CANCEL = "routine.cancel"
SETTINGS_APPLY = "settings.apply"  # the settings set on the admin page; FlowDesk keeps the last ones it got

# internal: asks the process holding the socket to close it (after unpairing)
SERVER_CLOSE = "server.close"

# what a FlowDesk can do, listed in its status's `features` (older versions list none)
FEATURE_WEB_SEARCH = "webSearch"
FEATURE_WEB_ROUTINES = "webRoutines"
FEATURE_WEB_ROUTINE_PROMPTS = "webRoutinePrompts"
FEATURE_MANAGED_SETTINGS = "managedSettings"  # takes its settings from the server (settings.apply)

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

SEARCH_SUCCEEDED = "succeeded"
SEARCH_NOTHING_FOUND = "nothingFound"
SEARCH_FAILED = "failed"

ROUTINE_SUCCEEDED = "succeeded"
ROUTINE_FAILED = "failed"
ROUTINE_CANCELLED = "cancelled"
