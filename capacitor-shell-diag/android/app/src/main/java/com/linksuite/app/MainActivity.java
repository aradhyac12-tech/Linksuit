package com.linksuite.app;

import android.os.Bundle;
import com.getcapacitor.BridgeActivity;
import com.linksuite.app.plugin.LinkSuitePlugin;

public class MainActivity extends BridgeActivity {
    @Override
    public void onCreate(Bundle savedInstanceState) {
        registerPlugin(LinkSuitePlugin.class);
        super.onCreate(savedInstanceState);
    }
}
