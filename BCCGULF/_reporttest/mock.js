window.Xrm = { WebApi: {
  retrieveMultipleRecords: function (entity, q) {
    return new Promise(function (resolve) {
      if (entity === "bcc_holiday") return resolve({ entities: [{ bcc_holidaydate: "2026-10-07", bcc_holidayenddate: "2026-10-08" }] });
      var fetch = decodeURIComponent(q.replace("?fetchXml=", ""));
      var page = +/page='(\d+)'/.exec(fetch)[1], count = +/count='(\d+)'/.exec(fetch)[1];
      var m = /value='(\d{4})-(\d{2})-01'/.exec(fetch); var y = +m[1], mo = +m[2];
      var dim = new Date(y, mo, 0).getDate(), all = [];
      var types = ["Annual Leave", "Sick Leave with Certificate", "Sick Leave without Certificate", "Leave without Pay", "Business Trip", "Bereavement Leave", "Compensatory Leave", "Paternity Leave", "Hajj Leave"];
      for (var e = 1; e <= 300; e++) for (var d = 1; d <= Math.min(dim, 21); d++) {
        if (e % 7 === 0 && d === 12) continue; // absent
        var r = { _new_employee_id_value: "emp" + e, new_date: y + "-" + String(mo).padStart(2, "0") + "-" + String(d).padStart(2, "0"),
          "br.name": "Employee " + e, "br.bcc_userid": "TGC" + String(e).padStart(4, "0"), bcc_intime: "08:0" + (d % 10), bcc_outtime: "17:00" };
        if (e <= 9 && d >= 13 && d <= 16) { r["lt.bcc_name"] = types[e - 1]; r._new_leaverequestid_value = "lr"; r.bcc_intime = null; r.bcc_outtime = null; }
        all.push(r);
      }
      resolve({ entities: all.slice((page - 1) * count, page * count) });
    });
  } } };
