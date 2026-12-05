package knoxward;

import java.io.BufferedWriter;
import java.io.File;
import java.io.FileNotFoundException;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.SocketException;
import java.nio.charset.StandardCharsets;
import java.nio.file.FileSystems;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardCopyOption;
import java.nio.file.StandardOpenOption;
import java.security.MessageDigest;
import java.time.Instant;
import java.time.LocalDateTime;
import java.time.ZoneId;
import java.time.format.DateTimeFormatter;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collection;
import java.util.HexFormat;
import java.util.LinkedHashMap;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.TimeUnit;
import knoxward.boot.Hook;

/** Works out which mod is behind each file, network, program and native code access, logs it and can cut the mod off. */
final class Monitor {
    private static final int KEPT = 2000;
    private static final long LOG_LIMIT = 10L << 20;
    private static final DateTimeFormatter TIME = DateTimeFormatter.ofPattern("HH:mm:ss"),
        STAMP = DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm:ss");

    static final class Event {
        final long time;
        final String action, target;
        final boolean blocked;
        int count = 1;

        Event(long time, String action, String target, boolean blocked) {
            this.time = time;
            this.action = action;
            this.target = target;
            this.blocked = blocked;
        }

        LocalDateTime when() { return LocalDateTime.ofInstant(Instant.ofEpochMilli(time), ZoneId.systemDefault()); }
        String clock() { return TIME.format(when()); }
    }

    static final class Mod {
        final String name, hash;
        final ArrayDeque<Event> events = new ArrayDeque<>();
        volatile long total;
        volatile boolean stopped;

        Mod(String name, String hash) {
            this.name = name;
            this.hash = hash;
        }
    }

    private static final Object SKIP = new Object(), GAME = new Object();
    // Anything done while this is set is KnoxWard's own work
    private static final ThreadLocal<Boolean> busy = ThreadLocal.withInitial(() -> false);
    private static final StackWalker walker = StackWalker.getInstance(StackWalker.Option.RETAIN_CLASS_REFERENCE);
    private static final Map<String, Mod> mods = new LinkedHashMap<>();
    private static final Map<String, Mod> jars = new ConcurrentHashMap<>();
    private static final LinkedBlockingQueue<String> lines = new LinkedBlockingQueue<>(20000);
    private static Path folder;
    private static String self;

    private static final ClassValue<Object> owners = new ClassValue<>() {
        @Override protected Object computeValue(Class<?> type) { return owner(type); }
    };

    private Monitor() {}

    static void start(Path shared, File agent) throws IOException {
        folder = shared;
        self = agent.getCanonicalPath();
        Files.createDirectories(shared);
        Path list = shared.resolve("mods.txt");
        if (Files.exists(list)) {
            for (String line : Files.readAllLines(list, StandardCharsets.UTF_8)) {
                String[] part = line.split("\t", 2);
                if (part.length != 2) continue;
                // A mod can ship a jar for each game version
                Mod same = mods.values().stream().filter(mod -> mod.name.equals(part[1])).findFirst().orElse(null);
                mods.put(part[0], same != null ? same : new Mod(part[1], part[0]));
            }
        }
        Thread writer = new Thread(Monitor::write, "KnoxWard-Log");
        writer.setDaemon(true);
        writer.start();
        // Loads what the hook needs before it goes live
        caller();
        describe("connect", new InetSocketAddress("127.0.0.1", 1), null);
        Hook.check = Monitor::on;
    }

    private static void on(String action, Object target, Object extra) throws Throwable {
        if (busy.get()) return;
        busy.set(true);
        Mod mod;
        try {
            mod = caller();
            if (mod == null) return;
            String where = describe(action, target, extra);
            if (where == null) return;
            boolean stopped = mod.stopped;
            record(mod, kind(action, extra), where, stopped);
            if (!stopped) return;
        } catch (Throwable t) {
            // The log must never break the game
            return;
        } finally {
            busy.set(false);
        }
        // The kinds of error each call already makes its callers deal with
        String message = "KnoxWard stopped " + mod.name;
        if (action.equals("connect")) throw new SocketException(message);
        if (action.equals("load native code")) throw new UnsatisfiedLinkError(message);
        if (target instanceof File && !action.equals("write")) throw new SecurityException(message);
        throw new FileNotFoundException(message);
    }

    /** The mod whose own code made the call, or null when it was the game. */
    private static Mod caller() {
        Object found = walker.walk(frames -> frames.map(frame -> owners.get(frame.getDeclaringClass()))
            .filter(owner -> owner != SKIP).findFirst().orElse(GAME));
        return found instanceof Mod mod ? mod : null;
    }

    private static Object owner(Class<?> type) {
        ClassLoader loader = type.getClassLoader();
        if (loader == null || loader == ClassLoader.getPlatformClassLoader()) return SKIP;
        String name = type.getName();
        if (name.startsWith("knoxward.")) return SKIP;
        if (name.startsWith("zombie.") || name.startsWith("se.krka.")) return GAME;
        var domain = type.getProtectionDomain();
        var source = domain == null ? null : domain.getCodeSource();
        if (source == null || source.getLocation() == null) return SKIP;
        boolean nested = busy.get();
        busy.set(true);
        try {
            return jar(new File(source.getLocation().toURI()).getCanonicalFile());
        } catch (Exception e) {
            return SKIP;
        } finally {
            busy.set(nested);
        }
    }

    // Libraries inside the game's jar are passed over, so a mod using one of them is still found behind it
    private static Object jar(File file) throws Exception {
        if (!file.isFile() || file.getName().equalsIgnoreCase("projectzomboid.jar")) return SKIP;
        Mod known = jars.get(file.getPath());
        if (known != null) return known;
        String hash = HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(Files.readAllBytes(file.toPath())));
        synchronized (mods) {
            Mod mod = mods.computeIfAbsent(hash, h -> new Mod(file.getName().replace(".jar", ""), h));
            jars.put(file.getPath(), mod);
            return mod;
        }
    }

    private static String kind(String action, Object extra) {
        if (!action.equals("open")) return action;
        if (extra instanceof Integer mode) return (mode & 1) != 0 ? "read" : "write";
        if (extra instanceof Collection<?> options) {
            for (Object option : options) {
                String name = String.valueOf(option);
                if (name.equals("WRITE") || name.equals("APPEND")) return "write";
                if (name.equals("DELETE_ON_CLOSE")) return "delete";
            }
        }
        return "read";
    }

    private static String describe(String action, Object target, Object extra) throws IOException {
        if (target instanceof InetSocketAddress address) return address.getHostString() + ":" + address.getPort();
        if (target instanceof ProcessBuilder builder) return String.join(" ", builder.command());
        if (target == null || action.equals("load native code")) return String.valueOf(target);
        if (target instanceof Path path && path.getFileSystem() != FileSystems.getDefault()) return null;
        String path = new File(target.toString()).getAbsolutePath();
        // Java itself opens jars to load their classes
        if (path.endsWith(".jar") && (path.equalsIgnoreCase(self) || jars.containsKey(new File(path).getCanonicalPath()))) return null;
        return extra instanceof File || extra instanceof Path ? path + " -> " + new File(extra.toString()).getAbsolutePath() : path;
    }

    private static void record(Mod mod, String action, String target, boolean blocked) {
        long now = System.currentTimeMillis();
        synchronized (mod) {
            mod.total++;
            Event last = mod.events.peekLast();
            // One call in a mod can pass through several of the watched Java methods
            if (last != null && now - last.time < 1000 && last.blocked == blocked && last.action.equals(action) && last.target.equals(target)) {
                last.count++;
                return;
            }
            Event event = new Event(now, action, target, blocked);
            mod.events.addLast(event);
            if (mod.events.size() > KEPT) mod.events.removeFirst();
            lines.offer(STAMP.format(event.when()) + "\t" + mod.name + "\t" + (blocked ? "BLOCKED " : "") + action + "\t" + target);
        }
    }

    static List<Mod> mods() {
        synchronized (mods) {
            return new ArrayList<>(new LinkedHashSet<>(mods.values()));
        }
    }

    /** Newest first. */
    static List<Event> events(Mod mod, int limit) {
        synchronized (mod) {
            List<Event> out = new ArrayList<>();
            for (var it = mod.events.descendingIterator(); it.hasNext() && out.size() < limit; ) out.add(it.next());
            return out;
        }
    }

    static Path folder() {
        return folder;
    }

    static String logFile() {
        return folder.resolve("access.log").toString();
    }

    /** Cuts the mod off now. KnoxWard reads stopped.txt and doesn't load it on the next launch. */
    static boolean stop(String hash) {
        Mod mod;
        synchronized (mods) {
            mod = mods.get(hash);
        }
        if (mod == null) return false;
        mod.stopped = true;
        lines.offer(STAMP.format(LocalDateTime.now()) + "\t" + mod.name + "\tSTOPPED BY PLAYER\t");
        boolean nested = busy.get();
        busy.set(true);
        try {
            Files.writeString(folder.resolve("stopped.txt"), hash + "\n", StandardOpenOption.CREATE, StandardOpenOption.APPEND);
        } catch (IOException e) {
            System.out.println("[KnoxWard] " + mod.name + " is stopped, but that could not be saved: " + e);
        } finally {
            busy.set(nested);
        }
        return true;
    }

    private static void write() {
        busy.set(true);
        Path log = folder.resolve("access.log");
        try {
            if (Files.exists(log) && Files.size(log) > LOG_LIMIT) {
                Files.move(log, folder.resolve("access.previous.log"), StandardCopyOption.REPLACE_EXISTING);
            }
            try (BufferedWriter out = Files.newBufferedWriter(log, StandardOpenOption.CREATE, StandardOpenOption.APPEND)) {
                while (true) {
                    String line = lines.poll(1, TimeUnit.SECONDS);
                    if (line == null) {
                        out.flush();
                        line = lines.take();
                    }
                    out.write(line + "\n");
                    if (lines.isEmpty()) out.flush();
                }
            }
        } catch (IOException | InterruptedException e) {
            System.out.println("[KnoxWard] The access log stopped: " + e);
        }
    }
}
