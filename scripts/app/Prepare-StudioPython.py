"""Copy the pinned base interpreter into a separate studio directory."""

import argparse
from hashlib import sha256
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from time import sleep


SEARCH_PATH_NAME = "python311._pth"
SEARCH_PATH = b"python311.zip\nDLLs\nLib\n.\n"


def read_inventory(config):
    settings = json.loads(config.read_bytes())
    root = Path(settings["pythonBaseRoot"])
    if not root.is_absolute():
        raise ValueError("The pinned Python base must be an absolute path.")
    inventory = json.loads(Path(settings["runtimeInventoryPath"]).read_bytes())
    declared = {Path(item["path"]): (item["bytes"], item["sha256"]) for item in inventory["files"]}
    if len(declared) != len(inventory["files"]):
        raise ValueError("Duplicate path in the pinned Python inventory.")
    files = {}
    for path, identity in declared.items():
        if path.is_relative_to(root):
            relative = path.relative_to(root)
            if ".." in relative.parts:
                raise ValueError("Invalid path in the pinned Python inventory.")
            files[relative] = identity
    if any(Path(name) not in files for name in ("python.exe", "python311.dll", "Lib/os.py")):
        raise ValueError("The pinned inventory does not contain a complete Windows Python base.")
    if Path(SEARCH_PATH_NAME) in files:
        raise ValueError("The original base already has a custom Python search path.")
    interpreter = Path(settings["pythonPath"])
    if interpreter != root / "python.exe":
        redirector = declared.get(root / "Lib/venv/scripts/nt/python.exe")
        if interpreter.name.lower() != "python.exe" or interpreter.parent.name.lower() != "scripts" \
                or redirector is None or declared.get(interpreter) != redirector:
            raise ValueError("The runtime uses an unsupported Python interpreter.")
    return root, files


def prepare(configs, destination):
    root, inventory = read_inventory(configs[0])
    if any(read_inventory(config) != (root, inventory) for config in configs[1:]):
        raise ValueError("The runtime configurations have different pinned Python bases.")
    destination = destination.absolute()
    destination = destination.parent.resolve(strict=True) / destination.name
    root = root.resolve(strict=True)
    if destination.is_relative_to(root) or root.is_relative_to(destination):
        raise ValueError("Choose a separate destination outside the original Python installation.")
    if destination.exists() or destination.is_symlink():
        raise FileExistsError("Choose a new destination directory.")
    with TemporaryDirectory(prefix=".studio-python-", dir=destination.parent) as work:
        staged = Path(work)
        for relative, (size, digest) in inventory.items():
            source = root / relative
            output = staged / relative
            output.parent.mkdir(parents=True, exist_ok=True)
            with source.open("rb") as data, output.open("xb") as copy:
                if copy_pinned(data, copy, size) != digest:
                    raise ValueError(f"The copied Python file differs from the pinned inventory: {relative}")
        (staged / SEARCH_PATH_NAME).write_bytes(SEARCH_PATH)
        publish(staged, destination)
    print(f"Copied and verified {len(inventory)} pinned Python files.")


def copy_pinned(source, output, size):
    if type(size) is not int or not 0 <= size <= 16 * 1024 ** 3:
        raise ValueError("Invalid file size in the pinned Python inventory.")
    digest = sha256()
    while size:
        block = source.read(min(size, 1024 * 1024))
        if not block:
            return None
        output.write(block)
        digest.update(block)
        size -= len(block)
    return None if source.read(1) else digest.hexdigest()


def publish(staged, destination):
    for attempt in range(20):
        try:
            staged.rename(destination)
            return
        except PermissionError as error:
            # Windows scanners can briefly hold a newly written file.
            if getattr(error, "winerror", None) not in (32, 33) or attempt == 19:
                raise
            sleep(0.1)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runtime-config", type=Path, action="append", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    prepare(args.runtime_config, args.output)
