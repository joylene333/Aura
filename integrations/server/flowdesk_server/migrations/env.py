"""Run by database.py: brings FlowDesk's tables up to date inside the transaction it opened."""

from alembic import context

from flowdesk_server.database import VERSION_TABLE, metadata

context.configure(connection=context.config.attributes["connection"], target_metadata=metadata, version_table=VERSION_TABLE)
with context.begin_transaction():
    context.run_migrations()
