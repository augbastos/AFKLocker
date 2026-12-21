import os
import sys

if __package__ in (None, ""):
    # Started as a directory ("python3 -I afklocker"): -I leaves the working
    # folder off sys.path, so put the folder that holds this package on it, and
    # take the package's own folder off so its modules cannot shadow others.
    here = os.path.dirname(os.path.abspath(__file__))
    sys.path[:] = [p for p in sys.path if os.path.abspath(p or ".") != here]
    sys.path.insert(0, os.path.dirname(here))

from afklocker.cli import main  # noqa: E402

if __name__ == "__main__":
    sys.exit(main())
