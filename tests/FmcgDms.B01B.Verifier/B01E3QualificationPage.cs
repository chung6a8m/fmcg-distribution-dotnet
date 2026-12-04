// This document is served exclusively by the nonce-owned browser verifier.
// It is NOT a product route or a grant of Owner authority.
internal static class B01E3QualificationPage
{
    internal const string Html = """
<!doctype html>
<html lang="vi"><meta charset="utf-8"><title>B01E.3 qualification only</title>
<style>body{font:16px system-ui;margin:2rem;max-width:64rem}form{border:1px solid #888;padding:1rem;margin:1rem 0}label{display:block;margin:.45rem 0}input:not([type=checkbox]){width:36rem;max-width:90%;padding:.3rem}button{padding:.5rem}output{display:block;white-space:pre-wrap}</style>
<h1>B01E.3 — Witness qualification only</h1>
<p>Chỉ dùng trong synthetic verifier cô lập. Không phải màn hình Owner đang được cấp quyền.</p>
<label>Mã truy cập DEV <input id="token" type="password" autocomplete="off" required></label>
<div id="forms"></div>
<script>
'use strict';
const specs = {
  address: {title:'Chốt địa chỉ giao B', fields:['tripId','customerId','selectionId','outletId']},
  cash: {title:'Đề nghị xác minh tiền B',fields:['tripId','customerId','selectionId','shipToSnapshotId','outletId','amount','counted']},
  verify: {title:'Xác minh tiền B độc lập',fields:['proposalCommandId','tripId','customerId','selectionId','shipToSnapshotId','outletId','amount','counted']}
};
for (const [operation,spec] of Object.entries(specs)) {
  const form=document.createElement('form'); form.id=operation;
  const title=document.createElement('h2'); title.textContent=spec.title; form.append(title);
  for(const name of spec.fields) {
    const label=document.createElement('label');label.textContent=name;
    const field=document.createElement('input'); field.name=name;
    field.type=name==='counted'?'checkbox':name==='amount'?'number':'text';
    field.required=name!=='outletId';
    if(name==='amount'){field.min='1';field.step='1';}
    label.append(field);form.append(label);
  }
  const button=document.createElement('button');button.type='submit';button.textContent=spec.title;
  const output=document.createElement('output');output.setAttribute('role','status');
  form.append(button,output);document.getElementById('forms').append(form);
  let original=null;
  form.addEventListener('submit',async event=>{
    event.preventDefault(); if(button.disabled || !navigator.onLine || !document.getElementById('token').value) return;
    if(!original) {
      const body={commandId:crypto.randomUUID()};
      for(const field of spec.fields){
        const input=form.elements.namedItem(field);
        body[field]=field==='counted'?input.checked:field==='amount'?Number(input.value):input.value||null;
      }
      if(operation!=='address')body.currency='VND';
      original=body;
    }
    button.disabled=true;
    try {
      const response=await fetch('/__b01e3-witness/'+operation,{method:'POST',cache:'no-store',
        headers:{'Content-Type':'application/json','Authorization':'Bearer '+document.getElementById('token').value},
        body:JSON.stringify(original),signal:AbortSignal.timeout(15000)});
      const text=await response.text();output.textContent='HTTP '+response.status+' '+text;
      if(response.status===200) { output.dataset.completed='true';return; }
      // A definitive rejection leaves this command visible; no automatic retry.
      if(response.status>=400 && response.status<500) return;
    } catch { output.textContent='Chưa rõ kết quả; giữ nguyên yêu cầu.';button.disabled=false; }
  });
}
</script>
</html>
""";
}
