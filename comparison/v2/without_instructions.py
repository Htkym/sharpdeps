import json
import subprocess
import sys


with subprocess.Popen(sys.argv[1:], stdin=sys.stdin, stdout=subprocess.PIPE) as server:
    for line in server.stdout:
        message = json.loads(line)
        result = message.get("result")
        if isinstance(result, dict) and "serverInfo" in result:
            result.pop("instructions", None)
            line = json.dumps(message, ensure_ascii=False).encode() + b"\n"
        sys.stdout.buffer.write(line)
        sys.stdout.buffer.flush()
    sys.exit(server.wait())
