if (typeof (AppAnnouncement) === "undefined") {
    var AppAnnouncement = {};
}

/**
 * Global banner for the model-driven app, shown under the header.
 * Reads the active rows of bcc_appannouncement (created by HR or by Power Automate).
 *
 * Called by the enable rule of a hidden button on the grid command bar (Application Ribbon),
 * which Dynamics evaluates each time a grid is opened:
 *   Function: AppAnnouncement.onGridLoad    Default: false
 */
AppAnnouncement = {
    config: {
        tableName: "bcc_appannouncement",
        idField: "bcc_appannouncementid",
        messageField: "bcc_message",
        levelField: "bcc_level",
        startField: "bcc_starton",
        endField: "bcc_endon",

        // Apps that show the banner (appid in the URL, lower case). Empty list = all apps.
        appIds: ["78020cb0-6554-4fc7-981e-4831e9bb6f57"], // Leave & Attendence Management

        // The rule runs on every grid and row selection; the table is read at most this often
        refreshMinutes: 5,

        // bcc_level option value → notification level (1 Success, 2 Error, 3 Warning, 4 Information)
        levels: {
            755700000: 4, // Information
            755700001: 3, // Warning
            755700002: 2, // Error
            755700003: 1  // Success
        }
    },

    lastCheck: 0,
    shown: {}, // announcement id + modified date → notification id; closed banners stay here, so they don't come back until a refresh

    /**
     * Enable rule. Always returns false, so the button itself is never visible.
     */
    onGridLoad: function () {
        try {
            var now = Date.now();
            if (now - AppAnnouncement.lastCheck >= AppAnnouncement.config.refreshMinutes * 60 * 1000) {
                AppAnnouncement.lastCheck = now;
                AppAnnouncement.refresh().catch(function (error) {
                    console.error("App announcements could not be loaded: " + error.message);
                });
            }
        } catch (error) {
            console.error("Error in AppAnnouncement.onGridLoad: " + error.message);
        }
        return false;
    },

    isEnabledForApp: function () {
        var appIds = AppAnnouncement.config.appIds;
        if (appIds.length === 0) return Promise.resolve(true);

        return Xrm.Utility.getGlobalContext().getCurrentAppProperties().then(function (app) {
            return appIds.indexOf(String(app.appId || "").replace(/[{}]/g, "").toLowerCase()) !== -1;
        });
    },

    /**
     * Show new announcements and remove the ones that ended, changed or were deactivated.
     */
    refresh: function () {
        var config = AppAnnouncement.config;

        return AppAnnouncement.isEnabledForApp().then(function (enabled) {
            if (!enabled) return;

            var now = new Date().toISOString();
            var query = "?$select=" + [config.messageField, config.levelField, "modifiedon"].join(",") +
                "&$filter=statecode eq 0 and " + config.startField + " le " + now +
                " and (" + config.endField + " eq null or " + config.endField + " ge " + now + ")" +
                "&$orderby=" + config.startField + " asc";

            return Xrm.WebApi.retrieveMultipleRecords(config.tableName, query).then(function (result) {
                var active = {};

                result.entities.forEach(function (row) {
                    if (!row[config.messageField]) return;
                    var key = row[config.idField] + "|" + row.modifiedon;
                    active[key] = true;
                    if (AppAnnouncement.shown[key]) return;

                    AppAnnouncement.shown[key] = Xrm.App.addGlobalNotification({
                        type: 2,
                        level: config.levels[row[config.levelField]] || 4,
                        message: row[config.messageField],
                        showCloseButton: true
                    });
                });

                Object.keys(AppAnnouncement.shown).forEach(function (key) {
                    if (active[key]) return;
                    var pending = AppAnnouncement.shown[key];
                    delete AppAnnouncement.shown[key];
                    pending.then(function (notificationId) {
                        return Xrm.App.clearGlobalNotification(notificationId);
                    }).catch(function (error) {
                        console.warn("Banner could not be removed: " + error.message);
                    });
                });
            });
        });
    }
};
