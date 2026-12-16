Write in Russian and follow writing.md. Start with domains/README.md for business rules
or frontend/README.md for client patterns. Use the root docs/README.md Recipes for code changes.

When splitting a specification, preserve its public headings and their order in the
original entry point. Link each heading to its new section. Update incoming links directly
and check duplicate heading suffixes. Keep the rule itself in one place.

Run python tools/docs_check.py from the repository root. Check that linked files are
tracked or included in the change and that path casing matches Git on Linux.
