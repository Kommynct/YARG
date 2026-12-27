// Decode a short, silent, non-reordered clip. On Jammy the wrong AVCodec
// frame-info slot hides the first 63 pictures, even when the clock runs.
#include <stdatomic.h>
#include <stdio.h>
#include <unistd.h>
#include <vlc/vlc.h>

static _Alignas(32) unsigned char pixels[96 * 64 * 4];
static atomic_int shown;

static void *lock_picture(void *opaque, void **planes)
{
    (void)opaque;
    *planes = pixels;
    return pixels;
}

static void display(void *opaque, void *picture)
{
    (void)opaque;
    (void)picture;
    atomic_fetch_add(&shown, 1);
}

int main(int argc, char **argv)
{
    if (argc != 2) return 2;
    const char *options[] = { "--aout=dummy", "--no-audio", "--no-video-title-show" };
    libvlc_instance_t *vlc = libvlc_new(3, options);
    if (!vlc) return 2;
    libvlc_media_t *media = libvlc_media_new_path(argv[1]);
    if (!media) return 2;
    libvlc_media_add_option(media, ":avcodec-threads=1");
    libvlc_media_add_option(media, ":avcodec-dr=0");
    libvlc_media_add_option(media, ":low-delay");
    libvlc_media_add_option(media, ":file-caching=100");
    libvlc_media_player_t *player = libvlc_media_player_new_from_media(vlc, media, NULL, NULL);
    libvlc_media_release(media);
    if (!player) return 2;
    libvlc_video_set_callbacks(player, lock_picture, NULL, display, NULL);
    libvlc_video_set_format(player, "RV32", 96, 64, 96 * 4);
    if (libvlc_media_player_play(player) != 0) return 2;
    for (int i = 0; i < 500 && atomic_load(&shown) < 10; ++i)
        usleep(10000);
    libvlc_media_player_stop_async(player);
    libvlc_media_player_release(player);
    libvlc_release(vlc);
    printf("Short H.264 clip presented %d pictures\n", atomic_load(&shown));
    return atomic_load(&shown) < 10;
}
