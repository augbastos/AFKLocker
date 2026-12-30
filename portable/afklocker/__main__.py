import os
import sys

if __package__ in (None, ""):
    # -I leaves the working folder off sys.path: add the package's parent, drop the package's own folder.
    here = os.path.dirname(os.path.abspath(__file__))
    sys.path[:] = [p for p in sys.path if os.path.abspath(p or ".") != here]
    sys.path.insert(0, os.path.dirname(here))

from afklocker.cli import main  # noqa: E402

if __name__ == "__main__":
    sys.exit(main())
