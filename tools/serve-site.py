"""Serves a published TianWen.UI.Web the way GitHub Pages does, for its browser tests.

    python3 tools/serve-site.py publish/wwwroot [--port 8650]

The folder answers under /tianwen/, the address its page was written for, and an address it does not have answers 404 with
the site's own 404.html, which is how a deep link such as /tianwen/sky-atlas reaches the page at all. `python -m http.server`
does neither. Only this computer can reach it.
"""
import argparse
import functools
import http.server
import pathlib

PREFIX = "/tianwen/"


class Site(http.server.SimpleHTTPRequestHandler):
    def translate_path(self, path):
        # Outside the prefix there is no site: a path nothing can have, so it is answered as missing.
        inside = path[len(PREFIX) - 1:] if path.startswith(PREFIX) else "/.outside-the-site"
        return super().translate_path(inside)

    def send_error(self, code, message=None, explain=None):
        page = pathlib.Path(self.directory, "404.html")
        if code != http.HTTPStatus.NOT_FOUND or not page.is_file():
            super().send_error(code, message, explain)
            return
        body = page.read_bytes()
        self.send_response(code)
        self.send_header("Content-Type", "text/html; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("site", type=pathlib.Path, help="the published wwwroot")
    parser.add_argument("--port", type=int, default=8650)
    args = parser.parse_args()
    if not (args.site / "index.html").is_file():
        parser.error(f"{args.site} holds no index.html")
    server = http.server.ThreadingHTTPServer(("127.0.0.1", args.port), functools.partial(Site, directory=str(args.site.resolve())))
    print(f"serving {args.site} at http://127.0.0.1:{args.port}{PREFIX}", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
