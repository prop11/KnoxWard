package zombie;

import java.lang.reflect.Method;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.List;

/** Runs the agent for real. It is in the game's package, so the monitor must take it for the game and log none of its own work. */
public final class GuardCheck {
    public static void main(String[] args) throws Throwable {
        Path dir = Files.createTempDirectory("knoxward-guard");
        Class<?> monitor = Class.forName("knoxward.Monitor");
        Method mods = open(monitor, "mods"), events = open(monitor, "events", Class.forName("knoxward.Monitor$Mod"), int.class);
        Files.writeString(dir.resolve("game.txt"), "the game's own file");
        require(((List<?>) mods.invoke(null)).isEmpty(), "the game's own access was logged as a mod");

        Object[][] acts = (Object[][]) Class.forName("testmod.TestMod").getMethod("acts", Path.class).invoke(null, dir);
        for (Object[] act : acts) check(act, mods, events, false);
        Object mod = ((List<?>) mods.invoke(null)).get(0);
        var hash = mod.getClass().getDeclaredField("hash");
        hash.setAccessible(true);
        require((boolean) open(monitor, "stop", String.class).invoke(null, hash.get(mod)), "stop did not find the mod");
        for (Object[] act : acts) check(act, mods, events, true);
        Files.writeString(dir.resolve("game.txt"), "the game still works");
        require(((List<?>) mods.invoke(null)).size() == 1, "one mod expected");

        Thread.sleep(1500);
        Path shared = Path.of(args[0]);
        require(Files.readString(shared.resolve("stopped.txt")).trim().equals(hash.get(mod)), "the stop was not saved");
        long blocked = Files.lines(shared.resolve("access.log")).filter(line -> line.contains("BLOCKED")).count();
        require(blocked >= 8, "blocked access missing from the log: " + blocked);

        long start = System.nanoTime();
        for (int i = 0; i < 20000; i++) Files.newInputStream(dir.resolve("game.txt")).close();
        System.out.printf("PASS %d kinds of access logged, then blocked; opening a game file takes %.1f us with the monitor on%n",
            acts.length, (System.nanoTime() - start) / 20000e3);
        System.exit(0);
    }

    private static void check(Object[] act, Method mods, Method events, boolean blocked) throws Throwable {
        Throwable thrown = null;
        try {
            act[1].getClass().getMethods();
            Method run = Class.forName("testmod.TestMod$Act").getMethod("run");
            run.setAccessible(true);
            run.invoke(act[1]);
        } catch (java.lang.reflect.InvocationTargetException e) {
            thrown = e.getCause();
            while (thrown instanceof java.lang.reflect.InvocationTargetException) thrown = thrown.getCause();
        }
        List<?> list = (List<?>) mods.invoke(null);
        require(list.size() == 1, act[0] + ": no mod found, " + thrown);
        List<?> last = (List<?>) events.invoke(null, list.get(0), 3);
        boolean found = false;
        for (Object event : last) {
            var action = event.getClass().getDeclaredField("action");
            var stopped = event.getClass().getDeclaredField("blocked");
            action.setAccessible(true);
            stopped.setAccessible(true);
            found |= action.get(event).equals(act[0]) && stopped.getBoolean(event) == blocked;
        }
        require(found, act[0] + " was not logged (blocked=" + blocked + ")");
        boolean refused = thrown != null && String.valueOf(thrown.getMessage()).contains("KnoxWard stopped");
        require(refused == blocked, act[0] + (blocked ? " got through after the stop: " : " was refused: ") + thrown);
    }

    private static Method open(Class<?> type, String name, Class<?>... args) throws Exception {
        Method method = type.getDeclaredMethod(name, args);
        method.setAccessible(true);
        return method;
    }

    private static void require(boolean ok, String what) {
        if (ok) return;
        System.out.println("FAIL " + what);
        System.exit(1);
    }
}
