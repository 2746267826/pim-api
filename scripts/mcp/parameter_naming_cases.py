"""Confirmed public parameter pairs for the standalone MCP tests."""

from typing import NamedTuple


class ParameterCase(NamedTuple):
    tool: str
    legacy: str
    canonical: str
    required: bool = True


PARAMETER_CASES = (
    ParameterCase("get_report", "report_id", "reportId"),
    ParameterCase("get_task_segments", "task_id", "taskId"),
    ParameterCase("get_event_by_id", "event_id", "eventId"),
    ParameterCase("get_task_by_id", "task_id", "taskId"),
    ParameterCase("get_habit_occurrences", "habit_id", "habitId"),
    ParameterCase("get_calendar_by_id", "calendar_id", "calendarId"),
    ParameterCase("get_task_checklist", "task_id", "taskId"),
    ParameterCase("get_quick_note", "note_id", "noteId"),
    ParameterCase("get_quick_note_attachment_meta", "attachment_id", "attachmentId"),
    ParameterCase("get_file", "file_id", "fileId"),
    ParameterCase("read_file_text", "file_id", "fileId"),
    ParameterCase("get_file_open_link", "file_id", "fileId"),
    ParameterCase("get_ai_requests", "from_time", "fromTime", required=False),
    ParameterCase("get_ai_usage_summary", "from_time", "fromTime"),
)
