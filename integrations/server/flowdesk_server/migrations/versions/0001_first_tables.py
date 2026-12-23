"""The first tables: computers, learned web tasks, settings, tips and the audit log."""

import sqlalchemy as sa
from alembic import op

revision = "0001"
down_revision = None
branch_labels = None
depends_on = None


def upgrade() -> None:
    op.create_table(
        "computers",
        sa.Column("id", sa.Text, primary_key=True), sa.Column("position", sa.BigInteger, nullable=False),
        sa.Column("name", sa.Text, nullable=False), sa.Column("owner", sa.Text), sa.Column("created_at", sa.Text, nullable=False),
        sa.Column("token_hash", sa.Text, nullable=False), sa.Column("a2a_key_hash", sa.Text, nullable=False),
        sa.Column("a2a_key_created_at", sa.Text, nullable=False), sa.Column("download_folder", sa.Text, nullable=False),
        sa.Column("settings", sa.Text), sa.Column("app_names", sa.Text))
    op.create_table(
        "web_routines",
        sa.Column("id", sa.Text, primary_key=True), sa.Column("position", sa.BigInteger, nullable=False),
        sa.Column("owner", sa.Text, nullable=False), sa.Column("shared", sa.Boolean, nullable=False), sa.Column("computer", sa.Text),
        sa.Column("source", sa.Text, nullable=False), sa.Column("approved", sa.Boolean, nullable=False),
        sa.Column("created_at", sa.Text, nullable=False), sa.Column("updated_at", sa.Text, nullable=False),
        sa.Column("content", sa.Text, nullable=False))
    op.create_table(
        "default_settings",
        sa.Column("id", sa.Text, primary_key=True), sa.Column("position", sa.BigInteger, nullable=False),
        sa.Column("content", sa.Text, nullable=False))
    op.create_table(
        "app_notes",
        sa.Column("id", sa.Text, primary_key=True), sa.Column("position", sa.BigInteger, nullable=False),
        sa.Column("application", sa.Text, nullable=False), sa.Column("note", sa.Text, nullable=False),
        sa.Column("approved", sa.Boolean, nullable=False), sa.Column("source", sa.Text, nullable=False), sa.Column("computer", sa.Text),
        sa.Column("created_at", sa.Text, nullable=False), sa.Column("updated_at", sa.Text, nullable=False))
    op.create_table(
        "audit_log",
        sa.Column("id", sa.BigInteger().with_variant(sa.Integer, "sqlite"), primary_key=True, autoincrement=True),
        sa.Column("at", sa.Text, nullable=False), sa.Column("actor", sa.Text, nullable=False),
        sa.Column("action", sa.Text, nullable=False), sa.Column("computer_id", sa.Text), sa.Column("computer", sa.Text),
        sa.Column("detail", sa.Text, nullable=False))
    op.create_index("ix_audit_log_at", "audit_log", ["at"])
    revisions = op.create_table("revisions", sa.Column("name", sa.Text, primary_key=True), sa.Column("number", sa.BigInteger, nullable=False))
    op.bulk_insert(revisions, [{"name": n, "number": 0} for n in ("computers", "web_routines", "default_settings", "app_notes")])
    op.create_table("server_info", sa.Column("name", sa.Text, primary_key=True), sa.Column("value", sa.Text, nullable=False))


def downgrade() -> None:
    for name in ("server_info", "revisions", "audit_log", "app_notes", "default_settings", "web_routines", "computers"):
        op.drop_table(name)
