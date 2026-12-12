"""Run from an administrator terminal on the relay host only."""
import sqlite3
import sys
from contextlib import closing
from pathlib import Path
from relay import credential, digest, epoch_ms

if __name__ == "__main__":
    if not sys.stdout.isatty():
        sys.exit("Use an interactive terminal. Do not redirect the recovery code.")
    path = Path("/var/lib/shuangpin-link/relay.sqlite").resolve(strict=True)
    code = credential()
    with closing(sqlite3.connect(path.as_uri() + "?mode=rw", uri=True)) as db, db:
        db.execute("INSERT OR REPLACE INTO recovery VALUES (1, ?, ?)", (digest(code), epoch_ms() + 600_000))
    print("One use, valid for ten minutes:", code)
