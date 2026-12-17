#ifndef MESSAGES_VIDEO_STILL_CONFINE_H
#define MESSAGES_VIDEO_STILL_CONFINE_H

/* What the process may use in all, the video it was given included. */
#define CONFINE_MEMORY_BYTES (512UL * 1024 * 1024)
/* Processor time, then time on the clock, after which the kernel ends the process. */
#define CONFINE_CPU_SECONDS 10
#define CONFINE_WALL_SECONDS 15

/* Gives up everything but reading standard input, writing standard output, memory and ending, for the rest of the
 * process's life. 0 once the kernel has accepted every part of it; -1 when any part was refused, and the caller must then
 * end without reading a byte of the video. */
int confine(void);

#endif
