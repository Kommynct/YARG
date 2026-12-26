"""Exercise the production SQLite views and carry-forward statement in memory."""
import re
import sqlite3
from pathlib import Path

source = (Path(__file__).parents[2] / "Assets/Script/Scores/ScoreDatabase.cs").read_text()
sql = lambda prefix: re.search(r'@"(' + prefix + r'[^"]+)"', source)[1]
db = sqlite3.connect(":memory:")
db.executescript("""
CREATE TABLE GameRecords(Id INTEGER PRIMARY KEY, SongChecksum BLOB, BandScore INTEGER, PlayedWithReplay INTEGER);
CREATE TABLE PlayerScores(Id INTEGER PRIMARY KEY, GameRecordId INTEGER, Instrument INTEGER, Difficulty INTEGER);
INSERT INTO GameRecords VALUES (1,'old',500,0),(2,'old',200,0),(3,'other',300,0);
INSERT INTO PlayerScores VALUES (1,1,0,4),(2,1,1,4),(3,2,0,3),(4,3,0,3);
""")
for kind in ("TABLE IF NOT EXISTS ChartScoreLinks", "TEMP VIEW ChartScores", "TEMP VIEW ChartBands"):
    db.execute(sql("CREATE " + kind))
carry = sql("INSERT OR IGNORE INTO ChartScoreLinks")
for old, new in [("old", "new"), ("old", "new"), ("new", "next")]:
    for instrument, difficulty in [(1, 4), (0, 3)]:
        db.execute(carry, (new, old, instrument, difficulty, new))
    assert db.execute("SELECT Id FROM ChartScores WHERE SongChecksum = ? ORDER BY Id", (new,)).fetchall() == [(2,), (3,)]
    assert db.execute("SELECT Id FROM ChartBands WHERE ChartChecksum = ?", (new,)).fetchall() == [(2,)]
assert db.execute("SELECT Id FROM ChartScores WHERE SongChecksum='other'").fetchall() == [(4,)]
assert db.execute("SELECT COUNT(*) FROM GameRecords").fetchone() == (3,)
assert db.execute("SELECT COUNT(*) FROM PlayerScores").fetchone() == (4,)
print("Chart score links preserve unaffected players, band eligibility, history and repeat registrations.")

db.executescript("""
ALTER TABLE PlayerScores ADD COLUMN PlayerId INTEGER DEFAULT 10;
ALTER TABLE PlayerScores ADD COLUMN IsReplay INTEGER DEFAULT 0;
CREATE TEMP TABLE CurrentLibrarySongHashes(SongChecksum BLOB PRIMARY KEY);
INSERT INTO CurrentLibrarySongHashes VALUES ('next'), ('other');
""")
overview = sql(r"SELECT ps\.\*, active\.SongChecksum")
def plays():
    return [(row[0], row[-1]) for row in db.execute(overview, (10,))]
assert plays() == [(2, "next"), (3, "next"), (4, "other")]
db.execute("INSERT INTO CurrentLibrarySongHashes VALUES ('old')")
assert plays() == [(1, "old"), (2, "old"), (3, "old"), (4, "other")]
print("Profile totals count each play once and prefer its original chart when present.")
