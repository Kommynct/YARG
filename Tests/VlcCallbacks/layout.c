// Compile with the headers installed by the same build as the shipped runtime.
#include <stddef.h>
#include <stdio.h>
#include <vlc/vlc.h>

int main(void)
{
    typedef struct libvlc_media_player_cbs callbacks;
    printf("%zu %zu %zu %zu %zu\n", sizeof(callbacks),
           offsetof(callbacks, on_rate_changed), offsetof(callbacks, on_position_changed),
           offsetof(callbacks, on_length_changed), offsetof(callbacks, on_track_list_changed));
}
