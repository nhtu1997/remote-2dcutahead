package com.raytools.cncremote;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Intent;
import android.os.Build;
import android.os.IBinder;

import androidx.annotation.Nullable;
import androidx.core.app.NotificationCompat;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.StandardCharsets;

public class CncMonitorService extends Service {

    private static final String CH_MONITOR = "cnc_monitor_bg";
    private static final String CH_ALERTS = "cnc_alerts_high";

    private volatile boolean running = false;
    private volatile String serverUrl = "";
    private volatile String token = "";
    private long lastSeenAlertId = 0;
    private boolean initialized = false;
    private Thread worker;

    @Override
    public void onCreate() {
        super.onCreate();
        createChannels();
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent != null) {
            String u = intent.getStringExtra("serverUrl");
            String t = intent.getStringExtra("token");
            if (u != null && !u.isEmpty()) serverUrl = u.replaceAll("/+$", "");
            if (t != null && !t.isEmpty()) token = t;
        }

        Notification fg = new NotificationCompat.Builder(this, CH_MONITOR)
                .setSmallIcon(R.drawable.ic_launcher)
                .setContentTitle("2DCut Remote đang giám sát máy CNC")
                .setContentText("Sẽ báo ngay khi có lỗi, dừng máy hoặc cắt xong")
                .setOngoing(true)
                .setPriority(NotificationCompat.PRIORITY_LOW)
                .setContentIntent(openAppIntent())
                .build();

        startForeground(1, fg);

        if (!running) {
            running = true;
            worker = new Thread(this::pollLoop);
            worker.setDaemon(true);
            worker.start();
        }
        return START_STICKY;
    }

    private void pollLoop() {
        while (running) {
            try {
                if (serverUrl != null && !serverUrl.isEmpty() && token != null && !token.isEmpty()) {
                    String resp = httpGet(serverUrl + "/api/alerts?since=" + lastSeenAlertId, token);
                    if (resp != null) {
                        JSONObject root = new JSONObject(resp);
                        if (root.optBoolean("ok", false)) {
                            JSONArray arr = root.optJSONArray("alerts");
                            if (arr != null && arr.length() > 0) {
                                for (int i = 0; i < arr.length(); i++) {
                                    JSONObject a = arr.getJSONObject(i);
                                    long id = a.optLong("id", 0);
                                    if (id > lastSeenAlertId) lastSeenAlertId = id;
                                    if (initialized) {
                                        showAlertNotification((int) (id % 10000) + 100,
                                                a.optString("title", "Thông báo CNC"),
                                                a.optString("message", ""));
                                    }
                                }
                            }
                            initialized = true;
                        }
                    }
                }
            } catch (Exception ignored) {}

            try {
                Thread.sleep(4000);
            } catch (InterruptedException e) {
                break;
            }
        }
    }

    private String httpGet(String urlStr, String authToken) {
        HttpURLConnection conn = null;
        try {
            URL url = new URL(urlStr);
            conn = (HttpURLConnection) url.openConnection();
            conn.setRequestMethod("GET");
            conn.setConnectTimeout(4000);
            conn.setReadTimeout(4000);
            conn.setRequestProperty("X-Auth-Token", authToken);
            int code = conn.getResponseCode();
            if (code != 200) return null;
            BufferedReader br = new BufferedReader(new InputStreamReader(conn.getInputStream(), StandardCharsets.UTF_8));
            StringBuilder sb = new StringBuilder();
            String line;
            while ((line = br.readLine()) != null) sb.append(line);
            br.close();
            return sb.toString();
        } catch (Exception e) {
            return null;
        } finally {
            if (conn != null) conn.disconnect();
        }
    }

    private void showAlertNotification(int notifId, String title, String message) {
        NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
        if (nm == null) return;
        Notification n = new NotificationCompat.Builder(this, CH_ALERTS)
                .setSmallIcon(R.drawable.ic_launcher)
                .setContentTitle(title)
                .setContentText(message)
                .setStyle(new NotificationCompat.BigTextStyle().bigText(message))
                .setPriority(NotificationCompat.PRIORITY_HIGH)
                .setDefaults(NotificationCompat.DEFAULT_ALL)
                .setAutoCancel(true)
                .setContentIntent(openAppIntent())
                .build();
        nm.notify(notifId, n);
    }

    private PendingIntent openAppIntent() {
        Intent i = new Intent(this, MainActivity.class);
        i.setFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP | Intent.FLAG_ACTIVITY_CLEAR_TOP);
        int flags = PendingIntent.FLAG_UPDATE_CURRENT;
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) flags |= PendingIntent.FLAG_IMMUTABLE;
        return PendingIntent.getActivity(this, 0, i, flags);
    }

    private void createChannels() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            NotificationManager nm = (NotificationManager) getSystemService(NOTIFICATION_SERVICE);
            if (nm == null) return;
            NotificationChannel bg = new NotificationChannel(CH_MONITOR, "Giám sát CNC nền", NotificationManager.IMPORTANCE_LOW);
            NotificationChannel hi = new NotificationChannel(CH_ALERTS, "Cảnh báo & Lỗi máy CNC", NotificationManager.IMPORTANCE_HIGH);
            hi.enableVibration(true);
            nm.createNotificationChannel(bg);
            nm.createNotificationChannel(hi);
        }
    }

    @Override
    public void onDestroy() {
        running = false;
        if (worker != null) worker.interrupt();
        super.onDestroy();
    }

    @Nullable
    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }
}
