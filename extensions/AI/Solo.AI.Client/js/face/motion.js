// How the face moves: the flight between two places, and the spring that holds it where it is.
// The curves and numbers are the native app's (OnboardingGuide.flying in Onboarding.swift, PieceSpring
// and StageSystem in Stage.swift). Change them there too, or the two stop being the same face.

export const eased = t => t * t * (3 - 2 * t);
const clamp = (v, low = 0, high = 1) => Math.min(Math.max(v, low), high);

// Turns are quaternions, [x, y, z, w].
export const still = [0, 0, 0, 1];
export function times(a, b) {
    return [
        a[3] * b[0] + a[0] * b[3] + a[1] * b[2] - a[2] * b[1],
        a[3] * b[1] - a[0] * b[2] + a[1] * b[3] + a[2] * b[0],
        a[3] * b[2] + a[0] * b[1] - a[1] * b[0] + a[2] * b[3],
        a[3] * b[3] - a[0] * b[0] - a[1] * b[1] - a[2] * b[2],
    ];
}
export function about(axis, angle) {
    const s = Math.sin(angle / 2);
    return [axis[0] * s, axis[1] * s, axis[2] * s, Math.cos(angle / 2)];
}
/** In degrees: about the upright first, then the level, then the line of sight. */
export function turn(x, y, z) {
    const degree = Math.PI / 180;
    return times(times(about([0, 1, 0], y * degree), about([1, 0, 0], x * degree)), about([0, 0, 1], z * degree));
}
export function between(a, b, t) {
    let dot = a[0] * b[0] + a[1] * b[1] + a[2] * b[2] + a[3] * b[3];
    if (dot < 0) { b = b.map(v => -v); dot = -dot; }
    if (dot > 0.9995) return unit(a.map((v, i) => v + (b[i] - v) * t));
    const whole = Math.acos(dot), s = Math.sin(whole);
    return a.map((v, i) => (Math.sin((1 - t) * whole) * v + Math.sin(t * whole) * b[i]) / s);
}
const unit = q => { const n = Math.hypot(...q); return q.map(v => v / n); };

/** How long a flight takes, in seconds, and the share of it after which the face is over its place. */
export const flight = { seconds: 1.7, arrival: 0.82 };

/**
 * Where the face is part of the way from one place to another. A place is a middle, a width, how flat
 * it is (1 is the picture, square to the eye) and which way it is turned.
 *
 * It rises before it goes and comes down from above, larger in the middle of the way; it turns to where
 * it is going and leans into it; it sinks a touch past its place and comes back. All of that is gone by
 * the end, where it is exactly the place it was sent to.
 */
export function flying(from, to, share) {
    const t = clamp(share), e = eased(Math.min(t / flight.arrival, 1)), u = 1 - e;
    const across = to.x - from.x, distance = Math.hypot(across, to.y - from.y);
    const much = Math.min(distance / 220, 1), lift = Math.min(distance * 0.3, 150);
    const first = [from.x - across * 0.08, from.y - lift], second = [to.x + across * 0.12, to.y - lift * 0.9];
    const curve = (a, b, c, d) => u * u * u * a + 3 * u * u * e * b + 3 * u * e * e * c + e * e * e * d;
    const landing = clamp((t - flight.arrival) / (1 - flight.arrival));
    const middle = much * Math.sin(Math.PI * t), way = across >= 0 ? 1 : -1;
    const lean = turn(much * -9 * Math.sin(2 * Math.PI * t), way * 24 * middle, way * -14 * middle);
    // It lies down late in the way and stands up early: for most of it, it is a solid thing.
    const flattening = to.flat >= from.flat ? clamp((t - 0.5) / 0.5) : Math.min(t / 0.5, 1);
    return {
        x: curve(from.x, first[0], second[0], to.x),
        y: curve(from.y, first[1], second[1], to.y) + Math.min(lift * 0.1, 9) * Math.sin(Math.PI * landing) ** 2,
        width: (from.width + (to.width - from.width) * e) * (1 + 0.16 * middle),
        flat: from.flat + (to.flat - from.flat) * eased(flattening),
        tilt: times(between(from.tilt, to.tilt, e), lean),
    };
}

/** The farthest it is pulled, in stage units, however far the pointer goes. The face is 0.4 wide. */
export const reach = 0.2;

/** Where a drag has it: with the pointer at first, then less and less, and a little toward the eye. */
export function pull(x, y) {
    const length = Math.hypot(x, y);
    if (length < 0.0001) return [0, 0, 0];
    const eased = reach * (1 - Math.exp(-length / reach));
    return [x / length * eased, y / length * eased, eased * 0.3];
}

/** The body on its spring: where it is, which way it faces, and how both are changing. */
export class Body {
    position = [0, 0, 0]; velocity = [0, 0, 0];
    facing = still; spin = [0, 0, 0];
    held = null; clock = 0;

    /** One frame on. A frame after a stall is not a second of motion. */
    step(seconds, { tilt, flat }) {
        const dt = Math.min(seconds, 1 / 30), phase = 1.3, up = 1 - flat;
        this.clock += dt;
        const p = this.position, limit = v => clamp(v, -reach, reach);
        const target = this.held ?? [0, 0, 0];
        const aim = [target[0], target[1] + 0.008 * up * Math.sin(this.clock * 0.9 + phase), target[2]];
        // Off to one side it turns to face where it has gone, as a card on a string would.
        const lean = times(about([0, 1, 0], limit(p[0]) * 2.2), about([1, 0, 0], -limit(p[1]) * 2.2));
        const rock = about([0, 1, 0], 0.1 * up * Math.sin(this.clock * 0.6 + phase));
        const facing = times(times(lean, rock), tilt);

        // In the hand it follows without overshooting; let go, it passes home once or twice.
        const [stiff, damp] = this.held ? [300, 34] : [150, 9];
        for (let i = 0; i < 3; i++) {
            this.velocity[i] += (stiff * (aim[i] - p[i]) - damp * this.velocity[i]) * dt;
            p[i] += this.velocity[i] * dt;
        }
        const f = this.facing;
        let error = times(facing, [-f[0], -f[1], -f[2], f[3]]);
        if (error[3] < 0) error = error.map(v => -v);
        const sine = Math.hypot(error[0], error[1], error[2]), angle = 2 * Math.atan2(sine, error[3]);
        for (let i = 0; i < 3; i++) {
            const push = sine > 0.00001 ? 120 * angle * error[i] / sine : 0;
            this.spin[i] += (push - 14 * this.spin[i]) * dt;
        }
        const speed = Math.hypot(...this.spin);
        if (speed > 0) this.facing = unit(times(about(this.spin.map(v => v / speed), speed * dt), f));
    }

    /** Exactly at rest, as a picture has to be. */
    settle(tilt = still) {
        this.position = [0, 0, 0]; this.velocity = [0, 0, 0]; this.facing = tilt; this.spin = [0, 0, 0]; this.held = null;
    }
}
