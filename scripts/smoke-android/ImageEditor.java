package io.github.winner798.keyboardpreview;

import android.app.Activity;
import android.content.*;
import android.net.Uri;
import android.os.Bundle;
import android.os.PersistableBundle;
import android.os.SystemClock;
import android.view.View;
import android.view.WindowInsets;
import android.view.WindowManager;
import android.view.inputmethod.*;
import android.widget.*;
import java.io.InputStream;
import java.util.Arrays;

/** An actual rich-content target. Runs only in the disposable test editor. */
public class ImageEditor extends Activity {
    private EditText imageInput;
    private LinearLayout webRoot;
    private TextView webState;

    @Override public void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        if (intent.getBooleanExtra("web", false) && webRoot != null) {
            android.webkit.WebView page = new android.webkit.WebView(this);
            page.getSettings().setBlockNetworkLoads(true);
            page.getSettings().setAllowFileAccess(false);
            page.getSettings().setJavaScriptEnabled(true);
            page.setWebViewClient(new android.webkit.WebViewClient() {
                @Override public void onPageFinished(android.webkit.WebView view, String url) {
                    if (!webRoot.getRootWindowInsets().isVisible(WindowInsets.Type.ime()))
                        webState.setText("Web button ready");
                }
            });
            webRoot.addView(page, new LinearLayout.LayoutParams(-1, 0, 1));
            page.loadDataWithBaseURL("https://example.invalid/", "<html><body style='margin:0'>" +
                "<button style='width:100%;height:100vh' onclick='copyWeb()'>Copy website</button>" +
                "<script>document.addEventListener('copy',function(e){" +
                "e.clipboardData.setData('text/html','<b>Web copy 0359</b>');" +
                "e.clipboardData.setData('text/plain','Web copy 0359');e.preventDefault();});" +
                "function copyWeb(){window.getSelection().selectAllChildren(document.querySelector('button'));document.execCommand('copy');}</script></body></html>",
                "text/html", "UTF-8", null);
        }
        if (intent.getBooleanExtra("paste", false) && imageInput != null) {
            imageInput.requestFocus();
            imageInput.post(new Runnable() {
                int attempts;
                @Override public void run() {
                    if (isFinishing() || isDestroyed() || ++attempts > 25) return;
                    WindowInsets insets = imageInput.getRootWindowInsets();
                    if (insets != null && insets.isVisible(WindowInsets.Type.ime())) return;
                    if (hasWindowFocus()) {
                        imageInput.requestFocus();
                        getSystemService(InputMethodManager.class).showSoftInput(imageInput, 0);
                    }
                    imageInput.postDelayed(this, 400);
                }
            });
        }
    }

    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        TextView result = new TextView(this);
        EditText input = new EditText(this) {
            @Override public InputConnection onCreateInputConnection(EditorInfo info) {
                InputConnection base = super.onCreateInputConnection(info);
                info.contentMimeTypes = new String[]{"image/png"};
                return new InputConnectionWrapper(base, false) {
                    @Override public boolean commitContent(InputContentInfo content, int flags, Bundle opts) {
                        try {
                            ClipDescription received = getSystemService(ClipboardManager.class).getPrimaryClipDescription();
                            if (received == null || (received.getExtras() != null &&
                                received.getExtras().getBoolean(ClipDescription.EXTRA_IS_SENSITIVE)))
                                throw new IllegalStateException("Received image marked sensitive");
                            content.requestPermission();
                            try (InputStream file = getContentResolver().openInputStream(content.getContentUri())) {
                                byte[] actual = new byte[ImageSource.PNG.length];
                                new java.io.DataInputStream(file).readFully(actual);
                                if (!Arrays.equals(ImageSource.PNG, actual) || file.read() != -1) throw new AssertionError();
                            } finally { content.releasePermission(); }
                            result.setText("Verified image pasted");
                            return true;
                        } catch (Exception failure) {
                            result.setText("Paste error " + failure.getClass().getSimpleName());
                            return false;
                        }
                    }
                };
            }
        };
        root.addView(input);
        root.addView(result);
        setContentView(root);
        if (getIntent().getBooleanExtra("textOnly", false)) {
            input.setVisibility(View.GONE);
            getWindow().setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_STATE_ALWAYS_HIDDEN);
            webRoot = root;
            webState = result;
            ClipboardManager manager = getSystemService(ClipboardManager.class);
            manager.addPrimaryClipChangedListener(() -> {
                if (isFinishing() || isDestroyed() || !hasWindowFocus()) return;
                ClipData data = manager.getPrimaryClip();
                if (data != null && data.getItemCount() == 1 &&
                    "Web copy 0359".contentEquals(String.valueOf(data.getItemAt(0).getText())) &&
                    !root.getRootWindowInsets().isVisible(WindowInsets.Type.ime()))
                    result.setText("Website copied while hidden");
                if (data == null || data.getItemCount() != 1 ||
                    !"Desktop reply fixture".contentEquals(String.valueOf(data.getItemAt(0).getText()))) return;
                if (root.getRootWindowInsets().isVisible(WindowInsets.Type.ime())) return;
                result.setText("Desktop reply received while hidden");
                input.setVisibility(View.VISIBLE);
                input.requestFocus();
                input.post(() -> getSystemService(InputMethodManager.class).showSoftInput(input, 0));
            });
            Button copy = new Button(this);
            copy.setText("Copy synthetic text");
            copy.setOnClickListener(view -> {
                WindowInsets insets = root.getRootWindowInsets();
                if (insets == null || insets.isVisible(WindowInsets.Type.ime())) return;
                ClipData clip = ClipData.newPlainText("fixture", "First copied item");
                clip.addItem(new ClipData.Item("Second copied item"));
                markSensitive(clip);
                getSystemService(ClipboardManager.class).setPrimaryClip(clip);
                copy.setEnabled(false);
                result.setText("Synthetic text copied");
            });
            root.addView(copy);
            return;
        }
        getWindow().setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_STATE_ALWAYS_VISIBLE);
        imageInput = input;
        ClipboardManager images = getSystemService(ClipboardManager.class);
        images.addPrimaryClipChangedListener(() -> {
            if (isFinishing() || isDestroyed() || !hasWindowFocus()) return;
            ClipData clip = images.getPrimaryClip();
            if (clip == null || clip.getItemCount() != 1) return;
            Uri image = clip.getItemAt(0).getUri();
            if (image != null && "io.github.winner798.shuangpinlink.link-images".equals(image.getAuthority()) &&
                    !"Verified image pasted".contentEquals(result.getText()))
                result.setText("Received desktop image in clipboard");
        });
        input.requestFocus();
        input.post(new Runnable() {
            final long end = SystemClock.uptimeMillis() + 35000;
            long shownAt;
            boolean hiding;
            @Override public void run() {
                if (isFinishing() || SystemClock.uptimeMillis() >= end) return;
                InputMethodManager manager = getSystemService(InputMethodManager.class);
                WindowInsets insets = input.getRootWindowInsets();
                if (hiding && hasWindowFocus() && insets != null && !insets.isVisible(WindowInsets.Type.ime())) {
                    Uri uri = Uri.parse("content://io.github.winner798.keyboardpreview.images/test.png");
                    ClipData clip = new ClipData("synthetic test image", new String[]{"image/png"}, new ClipData.Item(uri));
                    markSensitive(clip);
                    getSystemService(ClipboardManager.class).setPrimaryClip(clip);
                    result.setText("Synthetic image copied");
                    return;
                }
                if (hasWindowFocus() && manager.isActive(input) && insets != null && insets.isVisible(WindowInsets.Type.ime())) {
                    if (shownAt == 0) shownAt = SystemClock.uptimeMillis();
                    if (!hiding && SystemClock.uptimeMillis() - shownAt > 750) {
                        hiding = true;
                        manager.hideSoftInputFromWindow(input.getWindowToken(), 0);
                    }
                } else {
                    shownAt = 0;
                    if (hasWindowFocus()) {
                        input.requestFocus();
                        manager.showSoftInput(input, InputMethodManager.SHOW_IMPLICIT);
                    }
                }
                input.postDelayed(this, 300);
            }
        });
    }

    private static void markSensitive(ClipData clip) {
        PersistableBundle flags = new PersistableBundle();
        flags.putBoolean(ClipDescription.EXTRA_IS_SENSITIVE, true);
        clip.getDescription().setExtras(flags);
    }
}
