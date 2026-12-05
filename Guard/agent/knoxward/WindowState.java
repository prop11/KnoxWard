package knoxward;

import static java.lang.foreign.ValueLayout.ADDRESS;
import static java.lang.foreign.ValueLayout.JAVA_INT;
import static java.lang.foreign.ValueLayout.JAVA_LONG;

import java.lang.foreign.Arena;
import java.lang.foreign.FunctionDescriptor;
import java.lang.foreign.Linker;
import java.lang.foreign.MemoryLayout;
import java.lang.foreign.MemorySegment;
import java.lang.foreign.SymbolLookup;
import java.lang.invoke.MethodHandle;

/** Asks a Linux desktop to treat a window as fullscreen, which is what puts it above the taskbar. */
final class WindowState {
    private static final int CLIENT_MESSAGE = 33, EVENT_SIZE = 192;
    private static final long TO_WINDOW_MANAGER = 1L << 19 | 1L << 20;

    private WindowState() {}

    /** Uses its own connection to the desktop, so it can't disturb the game's. */
    static void fullscreen(long window, boolean on) throws Throwable {
        try (Arena arena = Arena.ofConfined()) {
            SymbolLookup x11 = SymbolLookup.libraryLookup("libX11.so.6", arena);
            MemorySegment display = (MemorySegment) call(x11, "XOpenDisplay", ADDRESS, ADDRESS).invokeExact(MemorySegment.NULL);
            if (display.address() == 0) return;
            try {
                long root = (long) call(x11, "XDefaultRootWindow", JAVA_LONG, ADDRESS).invokeExact(display);
                MethodHandle atom = call(x11, "XInternAtom", JAVA_LONG, ADDRESS, ADDRESS, JAVA_INT);
                long state = (long) atom.invokeExact(display, arena.allocateFrom("_NET_WM_STATE"), 0);
                long full = (long) atom.invokeExact(display, arena.allocateFrom("_NET_WM_STATE_FULLSCREEN"), 0);
                // An XClientMessageEvent as 64-bit Linux lays it out
                MemorySegment event = arena.allocate(EVENT_SIZE, 8);
                event.set(JAVA_INT, 0, CLIENT_MESSAGE);
                event.set(JAVA_LONG, 32, window);
                event.set(JAVA_LONG, 40, state);
                event.set(JAVA_INT, 48, 32);
                event.set(JAVA_LONG, 56, on ? 1 : 0);
                event.set(JAVA_LONG, 64, full);
                event.set(JAVA_LONG, 80, 1);
                int sent = (int) call(x11, "XSendEvent", JAVA_INT, ADDRESS, JAVA_LONG, JAVA_INT, JAVA_LONG, ADDRESS)
                    .invokeExact(display, root, 0, TO_WINDOW_MANAGER, event);
            } finally {
                // Also delivers the message
                int closed = (int) call(x11, "XCloseDisplay", JAVA_INT, ADDRESS).invokeExact(display);
            }
        }
    }

    private static MethodHandle call(SymbolLookup library, String name, MemoryLayout result, MemoryLayout... arguments) {
        return Linker.nativeLinker().downcallHandle(library.find(name).orElseThrow(), FunctionDescriptor.of(result, arguments));
    }
}
