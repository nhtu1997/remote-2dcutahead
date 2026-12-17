package com.raytools.cncremote;

import android.content.Intent;
import android.net.Uri;
import android.os.Build;
import android.provider.Settings;

import androidx.core.content.FileProvider;

import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.net.HttpURLConnection;
import java.net.URL;

public class GithubUpdater {

    public static void downloadAndInstall(final MainActivity activity, final String apkUrl, final String fileName) {
        new Thread(() -> {
            HttpURLConnection conn = null;
            try {
                activity.notifyJsDownloadProgress(0, "⏳ Đang kết nối GitHub...");

                File updateDir = new File(activity.getCacheDir(), "updates");
                if (!updateDir.exists()) updateDir.mkdirs();

                String safeName = (fileName != null && fileName.endsWith(".apk")) ? fileName : "update.apk";
                File apkFile = new File(updateDir, safeName);

                // Follow redirects manually if needed (GitHub release assets redirect to S3/objects.githubusercontent.com)
                URL url = new URL(apkUrl);
                int redirects = 0;
                while (redirects < 6) {
                    conn = (HttpURLConnection) url.openConnection();
                    conn.setInstanceFollowRedirects(true);
                    conn.setConnectTimeout(15000);
                    conn.setReadTimeout(30000);
                    conn.setRequestProperty("User-Agent", "2DCutAheadRemote-Android");
                    int code = conn.getResponseCode();
                    if (code == HttpURLConnection.HTTP_MOVED_TEMP || code == HttpURLConnection.HTTP_MOVED_PERM || code == 307 || code == 308) {
                        String loc = conn.getHeaderField("Location");
                        conn.disconnect();
                        url = new URL(loc);
                        redirects++;
                    } else {
                        break;
                    }
                }

                int total = conn.getContentLength();
                InputStream in = conn.getInputStream();
                FileOutputStream out = new FileOutputStream(apkFile);
                byte[] buf = new byte[16384];
                long downloaded = 0;
                int len;
                int lastPct = -1;

                while ((len = in.read(buf)) != -1) {
                    out.write(buf, 0, len);
                    downloaded += len;
                    if (total > 0) {
                        int pct = (int) ((downloaded * 100L) / total);
                        if (pct != lastPct && (pct % 5 == 0 || pct == 100)) {
                            lastPct = pct;
                            activity.notifyJsDownloadProgress(pct, null);
                        }
                    }
                }
                out.flush();
                out.close();
                in.close();

                activity.notifyJsDownloadProgress(100, "✅ Tải xong! Đang mở trình cài đặt...");

                activity.runOnUiThread(() -> installApk(activity, apkFile));
            } catch (Exception e) {
                activity.notifyJsDownloadProgress(0, "❌ Lỗi tải cập nhật: " + e.getMessage());
            } finally {
                if (conn != null) conn.disconnect();
            }
        }).start();
    }

    private static void installApk(MainActivity activity, File apkFile) {
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && !activity.getPackageManager().canRequestPackageInstalls()) {
                activity.notifyJsDownloadProgress(100, "⚠️ Hãy bật 'Cho phép cài đặt từ nguồn này' rồi bấm Cập nhật lại.");
                Intent perm = new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                        Uri.parse("package:" + activity.getPackageName()));
                activity.startActivity(perm);
                return;
            }

            Uri apkUri = FileProvider.getUriForFile(activity, activity.getPackageName() + ".fileprovider", apkFile);
            Intent intent = new Intent(Intent.ACTION_VIEW);
            intent.setDataAndType(apkUri, "application/vnd.android.package-archive");
            intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_ACTIVITY_NEW_TASK);
            activity.startActivity(intent);
        } catch (Exception e) {
            activity.notifyJsDownloadProgress(0, "❌ Không mở được trình cài đặt: " + e.getMessage());
        }
    }
}
