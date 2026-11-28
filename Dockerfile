# Build/run environment for the headless simulator + training (any Linux host with Docker).
# Game files are NOT in the image: mount your own copy of the game's managed DLLs at /work/_gamelib (see PROGRESS.md).
#   docker build -t sts2-rai .
#   docker run --rm -it -v "$PWD":/work -v /path/to/your/_gamelib:/work/_gamelib sts2-rai bash
FROM mcr.microsoft.com/dotnet/sdk:9.0
RUN apt-get update && apt-get install -y --no-install-recommends python3 python3-venv python3-pip git && rm -rf /var/lib/apt/lists/*
RUN python3 -m venv /opt/venv && /opt/venv/bin/pip install --no-cache-dir \
      torch==2.6.0 --index-url https://download.pytorch.org/whl/cpu && \
    /opt/venv/bin/pip install --no-cache-dir numpy==2.2.6 onnx==1.17.0
ENV PATH="/opt/venv/bin:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1
WORKDIR /work
