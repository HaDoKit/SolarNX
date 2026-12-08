#pragma once

#include <stdbool.h>
#include <stdint.h>

#include <SDL.h>
#include <libavutil/frame.h>

// The on-screen keyboard overlay (protocol 1.2, control.h): drawn over the streamed picture while
// the PC says a text field needs input. Main thread (SDL). frame is the just-decoded software frame
// (its Y plane picks the dark/light colour theme) and may be NULL.
void keyboardDraw(SDL_Renderer *renderer, const AVFrame *frame);
void keyboardExit(void);
