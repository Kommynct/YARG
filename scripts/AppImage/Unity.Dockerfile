# Match the real project editor; compilation runs only on the GitHub runner.
FROM unityci/editor:ubuntu-6000.3.5f2-linux-il2cpp-3
USER root
RUN find /etc/apt -maxdepth 2 -type f \( -name '*.list' -o -name '*.sources' \) \
      -exec sed -i -e 's|http://archive.ubuntu.com/ubuntu|https://archive.ubuntu.com/ubuntu|g' \
                   -e 's|http://security.ubuntu.com/ubuntu|https://security.ubuntu.com/ubuntu|g' {} \; \
 && apt-get -o Acquire::Retries=3 -o Acquire::https::Timeout=60 update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
      build-essential python3-pip git libhidapi-hidraw0 libusb-1.0-0 curl ca-certificates xz-utils \
      libxi6 libxxf86vm1 libxfixes3 libxrender1 libxkbcommon0 libsm6 libice6 libgl1 libegl1 \
 && python3 -m pip install --no-cache-dir cmake==3.31.6 \
 && rm -rf /var/lib/apt/lists/*

# Notes.blend has a BLENDER-v404 header; Ubuntu's Blender 3.0 cannot reliably
# import the project's newer source model. Keep the official tool pinned.
RUN curl --fail --location --retry 3 \
      https://download.blender.org/release/Blender4.4/blender-4.4.3-linux-x64.tar.xz \
      --output /tmp/blender.tar.xz \
 && echo '8d3be07d2bc412b502c6bfe3cfe3e22195a4164076867da987ce148d73c27946  /tmp/blender.tar.xz' | sha256sum --check \
 && mkdir -p /opt/blender \
 && tar -xJf /tmp/blender.tar.xz --strip-components=1 -C /opt/blender \
 && ln -s /opt/blender/blender /usr/local/bin/blender \
 && blender --background --factory-startup --version \
 && rm /tmp/blender.tar.xz

# GameCI mounts the runner-owned checkout here. Unity reads its revision
# and the Core gitlink from inside this disposable root-owned image.
RUN git config --system --add safe.directory /github/workspace \
 && git config --system --add safe.directory /github/workspace/YARG.Core
