"""Persistent, credential-masked publication events shared by the UI and worker."""
import json
from datetime import datetime, timezone
from app import db
from app.jobs import mask_secrets


def record(pub_id, key, state, message):
    if not pub_id:
        return
    with db.tx() as c:
        c.execute('INSERT INTO publication_events(pub_id,at,dest,state,message) VALUES (?,?,?,?,?)',
                  (int(pub_id), datetime.now(timezone.utc).isoformat(timespec='seconds'),
                   key or '', state or '', mask_secrets(str(message or ''))[:2000]))
        c.execute('DELETE FROM publication_events WHERE pub_id=? AND id NOT IN '
                  '(SELECT id FROM publication_events WHERE pub_id=? ORDER BY id DESC LIMIT 500)',
                  (int(pub_id), int(pub_id)))


def read(pub_id):
    rows = db.query('SELECT at,dest,state,message FROM publication_events WHERE pub_id=? ORDER BY id DESC LIMIT 500',
                    (int(pub_id),))
    return list(reversed(rows))


PAGE_SIZE = 30


def publications(offset=0, problems_only=False):
    """Return a page of local sends, without post text or draft data."""
    offset = max(0, int(offset))
    problem_dests = """
        FROM json_each(CASE WHEN json_valid(p.dests) THEN p.dests ELSE '[]' END) AS d
        WHERE (json_extract(d.value, '$.state') = 'error' OR json_extract(d.value, '$.originals_pending') = 1)
          AND NOT EXISTS (
              SELECT 1 FROM publication_checks c WHERE c.pub_id = p.id AND c.verified = 1
              AND c.dest = json_extract(d.value, '$.key')
              AND c.attempt = COALESCE(json_extract(d.value, '$.attempt'), '')
          )
    """
    where = f"WHERE EXISTS (SELECT 1 {problem_dests})" if problems_only else ""
    rows = db.query(f"""
        SELECT p.id, p.created, p.title, (SELECT COUNT(*) {problem_dests}) AS problems
        FROM publications AS p {where}
        ORDER BY p.id DESC LIMIT ? OFFSET ?
    """, (PAGE_SIZE + 1, offset))
    return {"items": rows[:PAGE_SIZE], "offset": offset, "limit": PAGE_SIZE, "has_more": len(rows) > PAGE_SIZE}


def detail(pub_id):
    rows = db.query("SELECT dests FROM publications WHERE id=?", (pub_id,))
    if not rows:
        raise ValueError("Публикация не найдена")
    dests = json.loads(rows[0]["dests"] or "[]")
    fields = ("key", "name", "attempt", "state", "outcome", "originals_pending", "message", "note")
    shown = [{key: d[key] for key in fields if key in d} for d in dests]
    for d in shown:
        for key in ("message", "note"):
            if d.get(key):
                d[key] = mask_secrets(d[key])
    from app.publish import delivery
    checks = delivery.saved(pub_id, dests)
    result = {"pub_id": pub_id, "events": read(pub_id), "dests": shown}
    if checks:
        result["checks"] = checks
    return result
