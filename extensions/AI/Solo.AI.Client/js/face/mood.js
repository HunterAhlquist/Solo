// What expression the face has: the frame of the drawing for what the chat is doing, and when it changes.
// The blink and the prod are the native guide's. Thinking and remembering are the Assistant's own.

/** Frames by tag. A drawing without one falls back to its first frame, as in the native app. */
export const frame = (sheet, tag, n = 0) => {
    const [from, to] = sheet.tags[tag] ?? [0, 0];
    return Math.min(from + n, to);
};

const span = (low, high, random) => low + random() * (high - low);

export class Mood {
    /** smile (on its way), idle, thinking, talking, remembering */
    now = 'smile';
    #next = 0; #shut = false; #again = false; #open = false; #thought = 0;
    #held = false; #prodded = 0;

    constructor(sheet, random = Math.random) { this.sheet = sheet; this.random = random; }

    set(mood, time) {
        if (mood === this.now) return;
        this.now = mood;
        this.#open = this.#shut = this.#again = false;
        this.#prodded = 0;
        if (mood === 'idle') this.#next = time + span(2200, 5600, this.random);
        if (mood === 'thinking') { this.#pick(); this.#next = time + 1000 + this.random() * 1000; }
    }

    mouth(open) { this.#open = open; }

    // Held, and for two seconds after it is let go. Counted again each time.
    grab() { this.#held = true; }
    release(time) { this.#held = false; this.#prodded = time + 2000; }

    /** The frame to show. Moods that own the face keep it when it is handled. */
    look(time) {
        const { sheet } = this;
        if (this.now === 'remembering') return frame(sheet, 'Remembering');
        if (this.now === 'talking') return frame(sheet, 'Talk', this.#open ? 1 : 0);
        if (this.now === 'thinking') {
            // Every second, and up to one more, picked again each time so that it never keeps time.
            if (time >= this.#next) { this.#pick(); this.#next = time + 1000 + this.random() * 1000; }
            return frame(sheet, 'Thinking', this.#thought);
        }
        if (this.#held || time < this.#prodded) return frame(sheet, 'Tap');
        if (this.now === 'smile') return frame(sheet, 'Smile');
        if (time >= this.#next) {
            if (this.#shut) {
                this.#shut = false;
                // Now and then twice in a row.
                this.#next = time + (this.#again ? 170 : span(2200, 5600, this.random));
            } else {
                this.#again = !this.#again && this.random() < 0.2;
                this.#shut = true;
                this.#next = time + 130;
            }
        }
        return frame(sheet, 'Idle', this.#shut ? 1 : 0);
    }

    #pick() {
        const [from, to] = this.sheet.tags.Thinking ?? [0, 0], count = to - from + 1;
        // Never the one it already has: a change that shows nothing reads as a stall.
        this.#thought = count < 2 ? 0 : (this.#thought + 1 + Math.floor(this.random() * (count - 1))) % count;
    }
}
