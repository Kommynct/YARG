# Match the real project editor; compilation runs only on the GitHub runner.
FROM unityci/editor:ubuntu-6000.3.5f2-linux-il2cpp-3
USER root
RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
      blender build-essential python3-pip git \
 && python3 -m pip install --no-cache-dir cmake==3.31.6 \
 && rm -rf /var/lib/apt/lists/*
