"""Веб-ресурсы, необходимые для открытия интерфейса."""
import re

ASSET_URL = re.compile(r'\b(?:src|href)="(/static/([^"?]+))"')


def read_page(web):
    """Возвращает HTML и имена отсутствующих ресурсов относительно app/web."""
    try:
        html = (web / "index.html").read_text(encoding="utf-8")
    except OSError:
        return "", ["index.html"]
    missing = [name for _, name in ASSET_URL.findall(html) if not (web / name).is_file()]
    return html, missing
