# Match the real project editor; compilation runs only on the GitHub runner.
FROM unityci/editor:ubuntu-6000.3.5f2-linux-il2cpp-3
USER root
RUN find /etc/apt -maxdepth 2 -type f \( -name '*.list' -o -name '*.sources' \) \
      -exec sed -i -e 's|http://archive.ubuntu.com/ubuntu|https://archive.ubuntu.com/ubuntu|g' \
                   -e 's|http://security.ubuntu.com/ubuntu|https://security.ubuntu.com/ubuntu|g' {} \; \
 && apt-get -o Acquire::Retries=3 -o Acquire::https::Timeout=60 update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
      blender build-essential python3-pip git libhidapi-hidraw0 \
 && python3 -m pip install --no-cache-dir cmake==3.31.6 \
 && rm -rf /var/lib/apt/lists/*
