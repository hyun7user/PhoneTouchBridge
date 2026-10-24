package dev.s20touch.surface;

import android.app.Activity;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Paint;
import android.graphics.Rect;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.os.VibrationEffect;
import android.os.Vibrator;
import android.os.VibratorManager;
import android.view.MotionEvent;
import android.view.View;
import android.view.Window;
import android.view.WindowInsets;
import android.view.WindowInsetsController;
import android.view.WindowManager;
import android.widget.Toast;

import java.io.BufferedOutputStream;
import java.io.IOException;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.atomic.AtomicInteger;

public final class MainActivity extends Activity {
    private TouchServer server;
    private Haptics haptics;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);

        FrameQueue queue = new FrameQueue();
        TouchSurface surface = new TouchSurface(this, queue);
        setContentView(surface);
        enterImmersiveMode(getWindow());
        haptics = new Haptics(this);
        server = new TouchServer(queue, surface);
        server.start();
        Toast.makeText(this, "PC 연결 대기 중 · 이 화면을 터치하면 PC로 전달됩니다", Toast.LENGTH_LONG).show();
    }

    @Override
    protected void onDestroy() {
        if (server != null) server.shutdown();
        if (haptics != null) haptics.set(false);
        super.onDestroy();
    }

    // Vibrates while the PC says the emulator vibrates. "On" must be repeated within a second
    // (the PC does so every 400 ms), otherwise vibration stops by itself.
    private static final class Haptics {
        private static final long SAFETY_MS = 1000;
        private final Vibrator vibrator;
        private final Handler handler = new Handler(Looper.getMainLooper());
        private final Runnable safetyStop = () -> set(false);
        private boolean on;

        Haptics(Activity activity) {
            Vibrator found;
            if (Build.VERSION.SDK_INT >= 31) {
                VibratorManager manager = activity.getSystemService(VibratorManager.class);
                found = manager == null ? null : manager.getDefaultVibrator();
            } else {
                found = (Vibrator) activity.getSystemService(VIBRATOR_SERVICE);
            }
            vibrator = found != null && found.hasVibrator() ? found : null;
        }

        synchronized void set(boolean value) {
            if (vibrator == null) return;
            handler.removeCallbacks(safetyStop);
            if (value) {
                if (!on) vibrator.vibrate(VibrationEffect.createWaveform(new long[]{0, 1000}, 0));
                handler.postDelayed(safetyStop, SAFETY_MS);
            } else if (on) {
                vibrator.cancel();
            }
            on = value;
        }
    }

    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (hasFocus) enterImmersiveMode(getWindow());
    }

    private static void enterImmersiveMode(Window window) {
        if (Build.VERSION.SDK_INT >= 30) {
            window.setDecorFitsSystemWindows(false);
            View decor = window.getDecorView();
            WindowInsetsController controller = decor.getWindowInsetsController();
            if (controller != null) {
                controller.hide(WindowInsets.Type.systemBars());
                controller.setSystemBarsBehavior(
                        WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
            } else {
                decor.post(() -> hideSystemBarsWhenReady(decor));
            }
        } else {
            window.getDecorView().setSystemUiVisibility(
                    View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                            | View.SYSTEM_UI_FLAG_FULLSCREEN
                            | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                            | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN
                            | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION
                            | View.SYSTEM_UI_FLAG_LAYOUT_STABLE);
        }
    }

    private static void hideSystemBarsWhenReady(View decor) {
        if (Build.VERSION.SDK_INT < 30 || !decor.isAttachedToWindow()) return;
        WindowInsetsController controller = decor.getWindowInsetsController();
        if (controller == null) return;
        controller.hide(WindowInsets.Type.systemBars());
        controller.setSystemBarsBehavior(
                WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE);
    }

    // Everything drawn here is temporary (fades out) so a long session cannot burn in the OLED.
    private static final class TouchSurface extends View {
        private static final long STATUS_MS = 3000;
        private static final long BAND_FLASH_MS = 1500;
        private static final long BAND_TOUCH_FLASH_MS = 1000;
        private final FrameQueue queue;
        private final Paint paint = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Paint fill = new Paint();
        private volatile boolean connected;
        private volatile long statusUntil;
        // Ignored band sent by the PC, normalized to the view width; empty when start >= end.
        private volatile float bandStart;
        private volatile float bandEnd;
        private volatile long bandFlashStart;
        private volatile long bandFlashUntil;
        private MotionEvent lastEvent;

        TouchSurface(Activity activity, FrameQueue queue) {
            super(activity);
            this.queue = queue;
            setBackgroundColor(Color.BLACK);
            paint.setStyle(Paint.Style.STROKE);
            paint.setStrokeWidth(3f);
            fill.setStyle(Paint.Style.FILL);
            setFocusable(true);
        }

        void setConnected(final boolean value) {
            connected = value;
            statusUntil = SystemClock.uptimeMillis() + STATUS_MS;
            postInvalidateOnAnimation();
            postDelayed(this::invalidate, STATUS_MS + 50);
        }

        // Called from the server thread when the PC sends band settings.
        void setBand(float start, float end, boolean flash) {
            bandStart = start;
            bandEnd = end;
            if (flash) flashBand(BAND_FLASH_MS);
            else postInvalidateOnAnimation();
        }

        private void flashBand(long duration) {
            if (bandEnd <= bandStart) return;
            long now = SystemClock.uptimeMillis();
            bandFlashStart = now;
            bandFlashUntil = now + duration;
            postInvalidateOnAnimation();
        }

        @Override
        protected void onSizeChanged(int width, int height, int oldWidth, int oldHeight) {
            if (Build.VERSION.SDK_INT >= 29) {
                List<Rect> exclusions = new ArrayList<>();
                exclusions.add(new Rect(0, 0, width, height));
                setSystemGestureExclusionRects(exclusions);
            }
        }

        @Override
        public boolean onTouchEvent(MotionEvent event) {
            if (event.getActionMasked() == MotionEvent.ACTION_DOWN) {
                requestUnbufferedDispatch(event);
            }

            byte type;
            byte changedId = (byte) 255;
            switch (event.getActionMasked()) {
                case MotionEvent.ACTION_DOWN:
                case MotionEvent.ACTION_POINTER_DOWN:
                    type = Frame.DOWN;
                    changedId = checkedPointerId(event, event.getActionIndex());
                    break;
                case MotionEvent.ACTION_MOVE:
                    type = Frame.MOVE;
                    break;
                case MotionEvent.ACTION_UP:
                case MotionEvent.ACTION_POINTER_UP:
                    type = Frame.UP;
                    changedId = checkedPointerId(event, event.getActionIndex());
                    break;
                case MotionEvent.ACTION_CANCEL:
                    type = Frame.CANCEL;
                    break;
                default:
                    return true;
            }

            Frame frame = Frame.fromMotionEvent(type, changedId,
                    queue.nextSequence(), event, getWidth(), getHeight());
            queue.offer(frame);
            if (type == Frame.DOWN && bandEnd > bandStart && getWidth() > 1) {
                // A finger landing in the ignored band briefly shows where the band is.
                float x = event.getX(event.getActionIndex()) / (getWidth() - 1);
                if (x > bandStart && x < bandEnd) flashBand(BAND_TOUCH_FLASH_MS);
            }
            replaceLastEvent(event);
            postInvalidateOnAnimation();
            return true;
        }

        private static byte checkedPointerId(MotionEvent event, int index) {
            int id = event.getPointerId(index);
            if (id < 0 || id > 254) throw new IllegalStateException("Unexpected pointer id: " + id);
            return (byte) id;
        }

        private void replaceLastEvent(MotionEvent event) {
            if (lastEvent != null) lastEvent.recycle();
            if (event.getActionMasked() == MotionEvent.ACTION_UP
                    || event.getActionMasked() == MotionEvent.ACTION_CANCEL) {
                lastEvent = null;
            } else {
                lastEvent = MotionEvent.obtain(event);
            }
        }

        @Override
        protected void onDraw(Canvas canvas) {
            super.onDraw(canvas);
            long now = SystemClock.uptimeMillis();
            if (now < statusUntil) {
                paint.setColor(connected ? 0xFF00C853 : 0xFFFF5252);
                canvas.drawCircle(24f, 24f, 9f, paint);
            }

            long flashEnd = bandFlashUntil;
            if (now < flashEnd && bandEnd > bandStart) {
                float remaining = (float) (flashEnd - now) / Math.max(1, flashEnd - bandFlashStart);
                int alpha = (int) (255 * Math.min(1f, remaining * 1.5f));
                float left = bandStart * getWidth();
                float right = bandEnd * getWidth();
                fill.setColor(Color.argb(alpha * 70 / 255, 255, 60, 60));
                canvas.drawRect(left, 0, right, getHeight(), fill);
                paint.setColor(Color.argb(alpha * 200 / 255, 255, 80, 80));
                canvas.drawLine(left, 0, left, getHeight(), paint);
                canvas.drawLine(right, 0, right, getHeight(), paint);
                postInvalidateOnAnimation();
            }

            MotionEvent snapshot = lastEvent;
            if (snapshot != null) {
                paint.setColor(0x5500E5FF);
                for (int i = 0; i < snapshot.getPointerCount(); i++)
                    canvas.drawCircle(snapshot.getX(i), snapshot.getY(i), 28f, paint);
            }
        }
    }

    private final class TouchServer extends Thread {
        private static final int PORT = 27183;
        private final FrameQueue queue;
        private final TouchSurface surface;
        private volatile boolean running = true;
        private ServerSocket serverSocket;
        private Socket clientSocket;

        TouchServer(FrameQueue queue, TouchSurface surface) {
            super("S20TouchServer");
            this.queue = queue;
            this.surface = surface;
            setDaemon(true);
        }

        @Override
        public void run() {
            try {
                serverSocket = new ServerSocket();
                serverSocket.setReuseAddress(true);
                serverSocket.bind(new InetSocketAddress(InetAddress.getLoopbackAddress(), PORT));
                while (running) {
                    try (Socket socket = serverSocket.accept()) {
                        clientSocket = socket;
                        socket.setTcpNoDelay(true);
                        socket.setKeepAlive(true);
                        surface.setConnected(true);
                        queue.resetForConnection();
                        startConfigReader(socket);
                        BufferedOutputStream output = new BufferedOutputStream(socket.getOutputStream(), 4096);
                        long lastIdleKeepAlive = 0;
                        while (running && !socket.isClosed()) {
                            Frame frame = queue.take(8);
                            long now = SystemClock.elapsedRealtime();
                            if (frame == null) frame = queue.heartbeat();
                            if (frame == null && now - lastIdleKeepAlive >= 500) {
                                frame = Frame.emptyHeartbeat(queue.nextSequence());
                                lastIdleKeepAlive = now;
                            }
                            if (frame != null) {
                                output.write(frame.encode());
                                output.flush();
                            }
                        }
                    } catch (IOException ignored) {
                        // ADB reconnect is expected; return to accept().
                    } finally {
                        clientSocket = null;
                        surface.setConnected(false);
                    }
                }
            } catch (IOException error) {
                if (running) {
                    runOnUiThread(() -> Toast.makeText(MainActivity.this,
                            "터치 서버 오류: " + error.getMessage(), Toast.LENGTH_LONG).show());
                }
            }
        }

        // PC -> phone messages on the same socket (see docs/protocol.md, CFG1). Older PC
        // bridges never send any, which is fine.
        private void startConfigReader(Socket socket) {
            Thread reader = new Thread(() -> {
                try {
                    java.io.DataInputStream input = new java.io.DataInputStream(socket.getInputStream());
                    byte[] magicBytes = new byte[4];
                    byte[] config = new byte[Frame.CONFIG_SIZE - 4];
                    while (running && !socket.isClosed()) {
                        input.readFully(magicBytes);
                        int magic = ByteBuffer.wrap(magicBytes).order(ByteOrder.LITTLE_ENDIAN).getInt();
                        if (magic == Frame.CONFIG_MAGIC) {
                            input.readFully(config);
                            ByteBuffer buffer = ByteBuffer.wrap(config).order(ByteOrder.LITTLE_ENDIAN);
                            float start = clamp(buffer.getFloat());
                            float end = clamp(buffer.getFloat());
                            boolean flash = buffer.get() != 0;
                            surface.setBand(start, end, flash);
                        } else if (magic == Frame.HAPTIC_MAGIC) {
                            haptics.set(input.readUnsignedByte() != 0);
                        } else {
                            return; // unknown data: stop reading
                        }
                    }
                } catch (IOException ignored) {
                    // Socket closed with the connection.
                } finally {
                    haptics.set(false);
                }
            }, "S20ConfigReader");
            reader.setDaemon(true);
            reader.start();
        }

        private float clamp(float value) {
            if (Float.isNaN(value)) return 0f;
            return Math.max(0f, Math.min(1f, value));
        }

        void shutdown() {
            running = false;
            closeQuietly(clientSocket);
            closeQuietly(serverSocket);
            interrupt();
        }

        private void closeQuietly(java.io.Closeable value) {
            if (value == null) return;
            try { value.close(); } catch (IOException ignored) { }
        }
    }

    private static final class FrameQueue {
        private static final int MAX_QUEUED = 64;
        private final ArrayDeque<Frame> frames = new ArrayDeque<>();
        private final LinkedHashMap<Byte, Contact> active = new LinkedHashMap<>();
        private final AtomicInteger sequence = new AtomicInteger();

        int nextSequence() {
            return sequence.incrementAndGet();
        }

        synchronized void offer(Frame frame) {
            updateActive(frame);
            if ((frame.type == Frame.MOVE || frame.type == Frame.HEARTBEAT) && !frames.isEmpty()) {
                Frame last = frames.peekLast();
                if (last.type == Frame.MOVE || last.type == Frame.HEARTBEAT) frames.removeLast();
            }
            if (frames.size() >= MAX_QUEUED && frame.type == Frame.MOVE) return;
            while (frames.size() >= MAX_QUEUED && removeOldestMove()) { }
            frames.addLast(frame);
            notifyAll();
        }

        synchronized Frame take(long timeoutMs) {
            if (frames.isEmpty()) {
                try { wait(timeoutMs); } catch (InterruptedException ignored) { Thread.currentThread().interrupt(); }
            }
            return frames.pollFirst();
        }

        synchronized Frame heartbeat() {
            if (active.isEmpty()) return null;
            Contact[] contacts = active.values().toArray(new Contact[0]);
            return new Frame(Frame.HEARTBEAT, (byte) 255, nextSequence(),
                    SystemClock.elapsedRealtimeNanos(), contacts);
        }

        synchronized void resetForConnection() {
            frames.clear();
            active.clear();
        }

        private void updateActive(Frame frame) {
            if (frame.type == Frame.CANCEL) {
                active.clear();
                return;
            }
            for (Contact contact : frame.contacts) active.put(contact.id, contact);
            if (frame.type == Frame.UP) active.remove(frame.changedId);
        }

        private boolean removeOldestMove() {
            Frame removable = null;
            for (Frame frame : frames) {
                if (frame.type == Frame.MOVE || frame.type == Frame.HEARTBEAT) {
                    removable = frame;
                    break;
                }
            }
            if (removable != null) {
                frames.remove(removable);
                return true;
            }
            // More than 64 state transitions cannot occur with the configured 10 contacts
            // in a normal gesture. If it does happen, allow temporary growth rather than
            // discarding a DOWN/UP/CANCEL transition.
            return false;
        }
    }

    private static final class Frame {
        static final byte DOWN = 1;
        static final byte MOVE = 2;
        static final byte UP = 3;
        static final byte CANCEL = 4;
        static final byte HEARTBEAT = 5;
        static final int MAGIC = 0x31505453;
        // PC -> phone band settings: u32 magic "CFG1", f32 band start, f32 band end, u8 flash.
        static final int CONFIG_MAGIC = 0x31474643;
        static final int CONFIG_SIZE = 13;
        // PC -> phone vibration: u32 magic "HAP1", u8 on (1) / off (0).
        static final int HAPTIC_MAGIC = 0x31504148;

        final byte type;
        final byte changedId;
        final int sequence;
        final long eventTimeNanos;
        final Contact[] contacts;

        Frame(byte type, byte changedId, int sequence, long eventTimeNanos, Contact[] contacts) {
            this.type = type;
            this.changedId = changedId;
            this.sequence = sequence;
            this.eventTimeNanos = eventTimeNanos;
            this.contacts = contacts;
        }

        static Frame fromMotionEvent(byte type, byte changedId, int sequence, MotionEvent event,
                                     int viewWidth, int viewHeight) {
            int count = event.getPointerCount();
            Contact[] contacts = new Contact[count];
            float width = Math.max(1, viewWidth - 1);
            float height = Math.max(1, viewHeight - 1);
            for (int i = 0; i < count; i++) {
                contacts[i] = new Contact(checkedId(event.getPointerId(i)),
                        clamp(event.getX(i) / width), clamp(event.getY(i) / height),
                        clamp(event.getPressure(i)));
            }
            return new Frame(type, changedId, sequence, event.getEventTime() * 1_000_000L, contacts);
        }

        static Frame emptyHeartbeat(int sequence) {
            return new Frame(HEARTBEAT, (byte) 255, sequence,
                    SystemClock.elapsedRealtimeNanos(), new Contact[0]);
        }

        byte[] encode() {
            ByteBuffer buffer = ByteBuffer.allocate(20 + contacts.length * 16)
                    .order(ByteOrder.LITTLE_ENDIAN);
            buffer.putInt(MAGIC);
            buffer.put((byte) 1);
            buffer.put(type);
            buffer.put(changedId);
            buffer.put((byte) contacts.length);
            buffer.putInt(sequence);
            buffer.putLong(eventTimeNanos);
            for (Contact contact : contacts) {
                buffer.put(contact.id);
                buffer.put((byte) 0).put((byte) 0).put((byte) 0);
                buffer.putFloat(contact.x);
                buffer.putFloat(contact.y);
                buffer.putFloat(contact.pressure);
            }
            return buffer.array();
        }

        private static byte checkedId(int value) {
            if (value < 0 || value > 254) throw new IllegalArgumentException("Pointer id out of range");
            return (byte) value;
        }

        private static float clamp(float value) {
            return Math.max(0f, Math.min(1f, value));
        }
    }

    private static final class Contact {
        final byte id;
        final float x;
        final float y;
        final float pressure;

        Contact(byte id, float x, float y, float pressure) {
            this.id = id;
            this.x = x;
            this.y = y;
            this.pressure = pressure;
        }
    }
}
