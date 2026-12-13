import { writeFile, readFile, rename } from 'node:fs/promises'
import { join } from 'node:path'
import { expect, test, type Page, type Locator, type BrowserContext, type Request } from '@playwright/test'
import { auth } from '../e2e-app03-7/return-refund'
import { app, accounting, c3, c4, d3, get, type Preview, type Closure, type ClosureHistory, type Work } from '../e2e-app05-2/fixture'

test('W3D positive persistent operational journey', async ({ browser, request }) => {
  const runId=process.env.APP02C1_RUN_ID!, tenant=process.env.B01W3D_TENANT!, mode=process.env.B01W3D_MODE!,
    phase=process.env.B01W3D_PHASE!, trip=process.env.B01W3D_TRIP!, nextTrip=process.env.B01W3D_NEXT_TRIP!,
    delivery=process.env.B01W3D_DELIVERY!, sourceLine=process.env.B01W3D_SOURCE_LINE!,
    aOrder=process.env.B01W3D_A_ORDER!, aLine=process.env.B01W3D_A_LINE!,
    aConfirm=process.env.B01W3D_A_CONFIRM!, aRight=process.env.B01W3D_A_RIGHT!,
    folder=process.env.B01W3D_POSITIVE_DIR!
  expect(['tenant-a','tenant-b']).toContain(tenant)
  expect(['b-only','mixed']).toContain(mode)
  const mixed=mode==='mixed'
  const calls: { path: string; request: unknown; response: any; httpStatus: number }[]=[]
  const reads: Record<string, unknown>={}
  const extras: Record<string, unknown>={}
  const contexts: BrowserContext[]=[]
  const closeReadTasks: Promise<void>[]=[]
  let phaseStatus='INCOMPLETE'
  const identities: unknown[]=[]
  const recoveries: {path:string; kind:string; role:string; request:object; httpStatus:number; response:unknown}[]=[]
  const actors: Record<string,string>={SOURCE:'c1-dev-sales',RECEIVER:tenant==='tenant-a'?'f05-receiver':'c1-dev-sales',CASHIER:'app03-cashier',ACCOUNTANT:'app03-d4-accountant',RECONCILER:'app03-d4-reconciler',OPS:'app05-tenant-ops',OWNER:'app03-owner'}
  async function save(status:string) {
    await writeFile(join(folder,'browser.json'),JSON.stringify({runId,tenant,mode,phase,trip,nextTrip,delivery,
      sourceLine,aOrder,aLine,aConfirm,aRight,calls,reads,extras,identities,recoveries,status},null,2))
  }
  async function openRole(role:string,path:string,beforeNavigate?: (page:Page)=>void) {
    // Each actor has its own browser storage; the durable DEV host, nonce and DB remain the same.
    const isolated=await browser.newContext({baseURL:process.env.APP02C1_WEB_URL!,serviceWorkers:'block'})
    contexts.push(isolated)
    const page=await isolated.newPage()
    await page.goto('/')
    const responsePromise=page.waitForResponse(r=>new URL(r.url()).pathname==='/api/synthetic/app03/session'&&r.request().method()==='GET')
    await page.getByLabel('Mã truy cập DEV').fill(process.env['APP03_'+role+'_TOKEN']!)
    await page.getByRole('button',{name:'Kết nối',exact:true}).click()
    const response=await responsePromise
    expect(response.status()).toBe(200)
    const identity=await response.json()
    expect(identity).toMatchObject({tenantId:tenant,actorId:actors[role],sessionId:runId})
    const permissions={sales:identity.sales===true,warehouse:identity.warehouse===true,
      cashier:identity.handoffRoles?.includes('cashier')===true,
      accountant:identity.accountingRoles?.includes('accountant')===true,
      reconciler:identity.accountingRoles?.includes('reconciler')===true,
      tripClose:identity.tripClose===true,owner:identity.owner===true}
    const required:Record<string,keyof typeof permissions>={SOURCE:'sales',RECEIVER:'warehouse',CASHIER:'cashier',
      ACCOUNTANT:'accountant',RECONCILER:'reconciler',OPS:'tripClose',OWNER:'owner'}
    expect(permissions[required[role]],'live role '+role).toBe(true)
    await expect(page.getByText(tenant+' · '+actors[role],{exact:true})).toBeVisible()
    await expect(page.getByRole('navigation',{name:'Công việc DEV'})).toBeVisible()
    beforeNavigate?.(page)
    await page.goto('/work/'+path)
    await expect(page.getByText(tenant+' · '+actors[role],{exact:true})).toBeVisible()
    const requested=new URL('/work/'+path,process.env.APP02C1_WEB_URL!)
    await expect(page).toHaveURL(url=>url.pathname===requested.pathname&&
      [...requested.searchParams].every(([key,value])=>url.searchParams.get(key)===value))
    identities.push({role,actorId:identity.actorId,tenantId:identity.tenantId,sessionId:identity.sessionId,
      businessDate:identity.businessDate,route:requested.pathname,permissions})
    await save('INCOMPLETE')
    return page
  }
  async function command(page:Page,path:string,label:string,scope:Page|Locator=page) {
    const [response]=await Promise.all([
      page.waitForResponse(r=>r.url().endsWith(path)&&r.request().method()==='POST',{timeout:20_000}),
      scope.getByRole('button',{name:label,exact:true}).click(),
    ])
    const body=await response.json()
    calls.push({path,request:response.request().postDataJSON(),response:body,httpStatus:response.status()})
    await save('INCOMPLETE')
    expect(response.status(),path).toBe(200)
    return body
  }
  async function recover(path:string,kind:string,role:string,body:object,status:number) {
    const response=await request.post(path,{headers:auth(role),data:body})
    const raw=await response.text()
    let value:unknown=null
    try{value=JSON.parse(raw)}catch{value=raw||null}
    recoveries.push({path,kind,role,request:body,httpStatus:response.status(),response:value})
    await save('INCOMPLETE')
    expect(response.status(),kind+' '+path).toBe(status)
    return value
  }
  async function successorRecovery(path:string,original:Record<string,unknown>,outcome:unknown) {
    expect(await recover(path,'replay','OPS',original,200)).toEqual(outcome)
    expect(await recover(path,'conflict','OPS',{...original,quantity:2},409)).toMatchObject({code:'COMMAND_PAYLOAD_CONFLICT'})
    await recover(path,'wrong-role','RECEIVER',original,403)
    await recover(path,'peer-tenant','PEER_OPS',original,403)
  }
  async function operationalRecovery(path:string,role:'SOURCE'|'RECEIVER',changed:Record<string,unknown>) {
    const original=calls[calls.length-1]
    expect(original.path).toBe(path)
    expect(await recover(path,'replay',role,original.request as object,200)).toEqual({...original.response,replayed:true})
    expect(await recover(path,'conflict',role,{...(original.request as object),...changed},409)).toMatchObject({status:'CONFLICT'})
    await recover(path,'wrong-role','OPS',original.request as object,403)
    await recover(path,'peer-tenant',role==='SOURCE'?'PEER_SOURCE':'PEER_RECEIVER',original.request as object,403)
  }
  async function checkpoint(name:string,data:unknown) {
    const file=join(folder,name+'.json')
    await writeFile(file+'.tmp',JSON.stringify(data))
    await rename(file+'.tmp',file)
  }
  async function waitSignal(name:string) {
    await expect.poll(async()=>{
      try{return await readFile(join(folder,name),'utf8')}catch{return ''}
    },{timeout:20_000}).toBe('READY')
  }
  async function transferWithRecovery(page:Page,path:string,form:Locator,source:Locator) {
    // Capture the actual UI envelope before forwarding; the parent arms a
    // scoped SQL rollback and observes two directed waiters in this owned DB.
    const pattern='**'+path
    let done!:()=>void, failed!:(error:unknown)=>void
    const dispatched=new Promise<void>((resolve,reject)=>{done=resolve;failed=reject})
    await page.route(pattern,async route=>{
      try {
        const original=route.request().postDataJSON() as Record<string,unknown>
        await checkpoint('transfer-intent',{path,request:original})
        await waitSignal('transfer-ready')
        const [first,second]=await Promise.all([
          route.fetch(),
          request.post(path,{headers:auth('OPS'),data:original})
        ])
        const receipts=await Promise.all([first,second].map(async result=>({
          httpStatus:result.status(),response:await result.json()
        })))
        expect(receipts.map(x=>x.httpStatus)).toEqual([200,200])
        expect(receipts[0].response).toEqual(receipts[1].response)
        extras.transferRace={path,request:original,receipts}
        await save('INCOMPLETE')
        // The upstream response has committed. Deliberately withhold it
        // from the browser; the real UI must retain its original intent.
        await route.abort('failed')
        done()
      }catch(error){
        await route.abort('failed').catch(()=>{})
        failed(error)
      }
    },{times:1})
    await form.getByRole('button',{name:'Chuyển HELD',exact:true}).click()
    await dispatched
    await expect(source.getByText('Chưa xác nhận được kết quả. Có thể gửi lại cùng yêu cầu.')).toBeVisible()
    const race=extras.transferRace as {path:string;request:Record<string,unknown>;receipts:{httpStatus:number;response:unknown}[]}
    const found=await get<any[]>(request,app+'/commands?commandId='+String(race.request.commandId),'OPS')
    expect(found).toEqual([expect.objectContaining({kind:'A_TRANSFER_HELD',tripId:trip,sourceId:aLine,status:'APPLIED'})])
    extras.transferHistory=found
    await checkpoint('transfer-committed',race)
    await waitSignal('transfer-restored')
    const result=await command(page,path,'Gửi lại yêu cầu kế nhiệm',source)
    expect(calls[calls.length-1].request).toEqual(race.request)
    expect(result).toEqual(race.receipts[0].response)
    extras.transferLostAckRecovered=true
    return result
  }
  const preview=(t:string)=>get<Preview>(request,app+'/'+t)
  const history=(t:string)=>get<ClosureHistory>(request,app+'/'+t+'/closure')
  async function finance(del:string,line:string) {
    const page=await openRole('ACCOUNTANT','finance?delivery='+del+'&source='+line)
    await expect(page.locator('li[data-delivery="'+del+'"]').getByRole('button')).toHaveAttribute('aria-pressed','true')
    for(const [suffix,label,status] of [['receive','Tiếp nhận nguồn','RECEIVED'],['post','Ghi sổ nguồn','POSTED']]){
      expect(await command(page,accounting+'/'+del+'/'+suffix,label)).toMatchObject({sourceLineId:line,status})
    }
  }
  // Passive witness of the actual Ops browser reads, not the independent
  // request-context preview/history probes. Keep only scoped response fields.
  function observeCloseReads(page:Page,path:string,records:Record<string,unknown>[]) {
    const pending=new Map<Request,Record<string,unknown>>()
    const start=performance.now()
    const elapsed=()=>Math.round(performance.now()-start)
    page.on('request',r=>{
      const route=new URL(r.url()).pathname
      if(r.method()!=='GET'||(route!==path&&route!==path+'/closure')) return
      const record:Record<string,unknown>={path:route,startedMs:elapsed()}
      pending.set(r,record)
      records.push(record)
    })
    page.on('requestfailed',r=>{
      const record=pending.get(r)
      if(record) Object.assign(record,{failed:true,finishedMs:elapsed()})
    })
    page.on('response',r=>{
      const record=pending.get(r.request())
      if(!record) return
      Object.assign(record,{httpStatus:r.status(),responseMs:elapsed()})
      if(r.status()!==200) return
      closeReadTasks.push(r.json().then(body=>{
        record.body=record.path===path
          ? {tripId:body.tripId,revision:body.revision,state:body.state,canAssign:body.canAssign,
             canClose:body.canClose,work:body.work?.map((w:Work)=>({sourceKind:w.sourceKind,sourceId:w.sourceId}))}
          : {closureId:body.closure===null?null:body.closure?.closureId,currentOpenWorkCount:body.currentOpenWorkCount}
      }).catch(()=>{record.bodyUnavailable=true}))
    })
  }
  async function close(t:string,del:string,line:string,day:string,remaining:boolean) {
    const financePage=await openRole('RECONCILER','finance')
    await financePage.getByLabel('Từ (gồm)').fill(day+'T00:00:00+07:00')
    await financePage.getByLabel('Cutoff (loại trừ)').fill(day+'T10:00:00+07:00')
    await financePage.getByLabel('Đối soát tính đến').fill(day+'T10:00:00+07:00')
    const report=await command(financePage,accounting+'/reconcile','Chạy đối soát')
    expect(report.report.status).toBe('RECONCILED_OK')
    expect(report.lines).toEqual([expect.objectContaining({sourceLineId:line,deliveryId:del,status:'RECONCILED_OK'})])
    const path=app+'/'+t
    const closeUi:Record<string,unknown>={trip:t,source:remaining?aLine:null,stage:'opening-ops'}
    const browserReads:Record<string,unknown>[]=[]
    closeUi.browserReads=browserReads
    extras.closeUi=closeUi
    await save('INCOMPLETE')
    const ops=await openRole('OPS','trip-close?trip='+t,page=>observeCloseReads(page,path,browserReads))
    const selected=ops.getByRole('combobox',{name:'Chuyến',exact:true})
    closeUi.stage='await-selected-trip'
    await expect(selected).toHaveValue(t)
    closeUi.selectedTrip=await selected.inputValue()
    let ready=await preview(t)
    closeUi.previewRevision=ready.revision
    await save('INCOMPLETE')
    if(remaining) {
      expect(ready).toMatchObject({state:'NEEDS_ASSIGNMENT',canClose:false,aLines:[expect.objectContaining({orderLineId:aLine,remaining:3,held:3})]})
      expect(ready.work).toEqual([expect.objectContaining({sourceKind:'A_REMAINDER',sourceId:aLine})])
      const row=ops.locator('[data-source-id="'+aLine+'"][data-source-kind="A_REMAINDER"]')
      const assignmentButton=row.getByRole('button',{name:'Giao việc',exact:true})
      closeUi.stage='await-assignment-button'
      await save('INCOMPLETE')
      await expect(assignmentButton).toBeVisible()
      await expect(assignmentButton).toBeEnabled()
      closeUi.assignment={sourceId:await row.getAttribute('data-source-id'),sourceKind:await row.getAttribute('data-source-kind'),
        revision:ready.revision,buttonVisible:true,buttonEnabled:true}
      closeUi.stage='assignment-button-ready'
      await save('INCOMPLETE')
      await assignmentButton.press('Enter')
      closeUi.stage='await-assignment-form'
      const form=row.getByRole('form',{name:/^Giao việc · /})
      await expect(form).toBeVisible()
      const assignee=form.getByLabel('Người phụ trách')
      await expect(assignee).toBeVisible()
      await expect(assignee).toBeEnabled()
      closeUi.stage='assignment-form-visible'
      Object.assign(closeUi.assignment as object,{formVisible:true})
      await save('INCOMPLETE')
      await assignee.selectOption('app05-assignee')
      await row.getByLabel('Hạn xử lý (ICT)').fill('2026-11-24T12:00')
      await row.getByLabel('Hành động tiếp theo').fill('Xếp chuyến kế nhiệm 3 EA')
      await row.getByLabel('Lý do').fill('Bàn giao ca DEV W3D')
      const assignment=await command(ops,path+'/follow-ups','Lưu giao việc',row)
      extras.followUpId=assignment.followUpId
      const original=calls[calls.length-1].request as Record<string,unknown>
      expect(original).toMatchObject({sourceKind:'A_REMAINDER',sourceId:aLine,expectedRevision:ready.revision})
      expect(await recover(path+'/follow-ups','replay','OPS',original,200)).toEqual(assignment)
      expect(await recover(path+'/follow-ups','conflict','OPS',{...original,nextAction:'Khác nội dung gốc'},409)).toMatchObject({code:'COMMAND_PAYLOAD_CONFLICT'})
      await recover(path+'/follow-ups','wrong-role','RECEIVER',original,403)
      await recover(path+'/follow-ups','peer-tenant','PEER_OPS',original,403)
      ready=await preview(t)
      expect(ready.state).toBe('READY_WITH_WORK')
    } else expect(ready).toMatchObject({state:'READY',work:[]})
    expect(ready.canClose).toBe(true)
    reads.ready=ready
    closeUi.previewRevision=ready.revision
    closeUi.stage='await-close-button'
    await save('INCOMPLETE')
    const closeButton=ops.getByRole('button',{name:'Đóng chuyến',exact:true})
    await expect(closeButton).toBeVisible()
    await expect(closeButton).toBeEnabled()
    closeUi.close={revision:ready.revision,buttonVisible:true,buttonEnabled:true}
    closeUi.stage='close-button-ready'
    await save('INCOMPLETE')
    await closeButton.press('Enter')
    closeUi.stage='await-close-dialog'
    const dialog=ops.getByRole('dialog',{name:'Xác nhận đóng chuyến'})
    await expect(dialog).toBeVisible()
    await expect(dialog.getByRole('button',{name:'Xác nhận đóng chuyến',exact:true})).toBeEnabled()
    Object.assign(closeUi.close as object,{dialogVisible:true})
    closeUi.stage='close-dialog-visible'
    await save('INCOMPLETE')
    const closure:Closure=await command(ops,path+'/close','Xác nhận đóng chuyến',dialog)
    expect(calls[calls.length-1].request).toMatchObject({expectedRevision:ready.revision})
    closeUi.stage='close-outcome-observed'
    expect(closure).toMatchObject({tripId:t,status:remaining?'CLOSED_WITH_OPEN_CASES':'CLOSED',openWorkCount:remaining?1:0})
    const original=calls[calls.length-1]
    expect(await recover(path+'/close','replay','OPS',original.request as object,200)).toEqual(closure)
    reads.closure=await history(t)
    expect(reads.closure).toEqual({closure,currentOpenWorkCount:remaining?1:0})
    const owner=await openRole('OWNER','owner')
    await expect(owner.getByRole('heading',{name:'Tổng quan Chủ NPP',exact:true})).toBeVisible()
    const reportPromise=owner.waitForResponse(r=>new URL(r.url()).pathname==='/api/synthetic/app03/owner-overview'&&r.request().method()==='GET')
    await owner.getByRole('button',{name:'Tải lại số liệu',exact:true}).click()
    const ownerResponse=await reportPromise
    expect(ownerResponse.status()).toBe(200)
    const reportBody=await ownerResponse.json()
    expect(reportBody).toMatchObject({tenantId:tenant})
    reads.owner=reportBody
    const metricName=day==='2026-11-23'?'Dư nợ B':'Dư nợ A'
    await owner.getByRole('button',{name:metricName+' · VND',exact:true}).click()
    const table=owner.getByRole('table',{name:'Nguồn '+metricName,exact:true})
    const sourceRow=table.getByRole('row').filter({hasText:del})
    await expect(sourceRow).toHaveCount(1)
    const expectedAmount=day==='2026-11-23'?'0 VND':'54.000 VND'
    await expect.poll(async()=> (await sourceRow.getByRole('cell').last().innerText()).replace(/^Giá trị\s*/,'').trim()).toBe(expectedAmount)
    extras.ownerUi={metric:day==='2026-11-23'?'ar-b':'ar-a',delivery:del,rowText:await sourceRow.innerText(),
      valueText:await sourceRow.getByRole('cell').last().innerText()}
    await save('INCOMPLETE')
  }
  await save('INCOMPLETE')
  try {
  if(phase==='day1-settle') {
    const sales=await openRole('SOURCE','settlement?trip='+trip)
    await sales.getByLabel('Số tiền đề nghị nộp').fill('40000')
    expect(await command(sales,d3+'/offer','Gửi đề nghị nộp tiền')).toMatchObject({status:'APPLIED'})
    const cashier=await openRole('CASHIER','settlement?trip='+trip)
    await expect(cashier.getByRole('combobox',{name:'Chuyến',exact:true})).toHaveValue(trip)
    await cashier.getByLabel('Số tiền kiểm đếm (VND)',{exact:true}).fill('40000')
    await cashier.getByLabel('Tôi đã kiểm đếm thực tế',{exact:true}).check()
    expect(await command(cashier,d3+'/accept','Xác nhận kiểm đếm')).toMatchObject({status:'APPLIED',outcomeCode:'CASH_HANDOVER_ACCEPTED'})
    const warehouse=await openRole('RECEIVER','settlement?trip='+trip)
    expect(await command(warehouse,d3+'/unload','Trả hàng tồn xe')).toMatchObject({status:'APPLIED',outcomeCode:'TRIP_REMAINDER_UNLOADED'})
    const original=calls[calls.length-1]
    expect(await recover(d3+'/unload','replay','RECEIVER',original.request as object,200)).toMatchObject({status:'APPLIED',sourceId:original.response.sourceId,replayed:true})
    reads.settled=await get(request,d3+'/trips/'+trip,'SOURCE')
    expect(reads.settled).toMatchObject({tripStatus:'RECONCILING',custody:0,fund:40000,tripQty:0,bQuota:0,aHold:mixed?3:0})
    await finance(delivery,sourceLine)
  } else if(phase==='day1-close') await close(trip,delivery,sourceLine,'2026-11-23',mixed)
  else if(phase==='nextday-read') {
    const ops=await openRole('OPS','trip-close?trip='+trip)
    const oldClosure=await history(trip)
    expect(oldClosure).toMatchObject({closure:{tripId:trip,status:'CLOSED'},currentOpenWorkCount:0})
    await expect(ops.getByText(oldClosure.closure!.closureId,{exact:true})).toBeVisible()
    reads.original=oldClosure
    extras.nextDayRead={closureId:oldClosure.closure!.closureId,visible:await ops.getByText(oldClosure.closure!.closureId,{exact:true}).isVisible()}
    reads.next=await preview(nextTrip)
    expect(reads.next).toMatchObject({canClose:false})
  } else if(phase==='day2-deliver'&&mixed) {
    const path=app+'/'+trip+'/a-remainders/'+aLine
    const scope=await get<any>(request,path+'/successors')
    expect(scope).toMatchObject({confirmSourceId:aConfirm,rights:[expect.objectContaining({rightId:aRight,held:3,returned:3})]})
    const ops=await openRole('OPS','trip-close?trip='+trip)
    const row=ops.locator('[data-source-id="'+aLine+'"]')
    const assignForm=row.getByRole('form',{name:'Xếp chuyến kế nhiệm'})
    await assignForm.getByLabel('Chuyến đích').selectOption(nextTrip)
    await assignForm.getByLabel('Lượng xếp chuyến (EA)').fill('3')
    const assigned=await command(ops,path+'/assign-successor','Xếp chuyến',assignForm)
    const binding=assigned.bindingId
    expect(binding).toBeTruthy()
    extras.binding=binding
    await successorRecovery(path+'/assign-successor',calls[calls.length-1].request as Record<string,unknown>,assigned)
    const transferForm=row.getByRole('form',{name:'Chuyển HELD'})
    await transferForm.getByLabel('Phần đã xếp').selectOption(binding)
    await transferForm.getByLabel('Quyền giữ gốc').selectOption(aRight)
    await transferForm.getByLabel('Lượng chuyển HELD (EA)').fill('3')
    const transfer=await transferWithRecovery(ops,path+'/transfer-held',transferForm,row)
    expect(transfer).toMatchObject({quantity:3,returned:3})
    extras.successorRight=transfer.successorRightId
    await successorRecovery(path+'/transfer-held',calls[calls.length-1].request as Record<string,unknown>,transfer)
    const pendingRights=await get<any[]>(request,c3+'/trips/'+nextTrip+'/rights','RECEIVER')
    expect(pendingRights).toContainEqual(expect.objectContaining({id:transfer.successorRightId,vehicleOpeningRequired:true}))
    reads.pendingRights=pendingRights
    await save('INCOMPLETE')
    const kho=await openRole('RECEIVER','load?trip='+nextTrip+'&order='+aOrder)
    const panel=kho.getByRole('region',{name:'Lập đợt nạp'})
    await panel.getByRole('checkbox',{name:'Xác nhận xe không có tồn đầu SKU này'}).check()
    expect(await command(kho,c3+'/open-a-vehicle','Chuẩn bị tồn xe 0/0',panel)).toMatchObject({status:'APPLIED',outcomeCode:'A_VEHICLE_OPENED'})
    await operationalRecovery(c3+'/open-a-vehicle','RECEIVER',{confirmed:false})
    await kho.getByLabel('Số lượng nạp dòng 1').fill('3')
    expect(await command(kho,c3+'/load','Nạp hàng')).toMatchObject({status:'APPLIED'})
    const loadInput=calls[calls.length-1].request as {lines:Record<string,unknown>[]}
    expect(loadInput.lines).toHaveLength(1)
    await operationalRecovery(c3+'/load','RECEIVER',{lines:[{...loadInput.lines[0],quantity:'2'}]})
    const sales=await openRole('SOURCE','delivery?trip='+nextTrip)
    await sales.getByLabel(/Số lượng đã giao dòng/).fill('3')
    expect(await command(sales,c4+'/deliver','Xác nhận đã giao')).toMatchObject({status:'APPLIED'})
    await operationalRecovery(c4+'/deliver','SOURCE',{quantity:'2'})
    const warehouse=await openRole('RECEIVER','settlement?trip='+nextTrip)
    expect(await command(warehouse,d3+'/unload','Bàn giao để đối soát')).toMatchObject({status:'APPLIED'})
    const unloaded=calls[calls.length-1]
    expect(await recover(d3+'/unload','replay','RECEIVER',unloaded.request as object,200)).toEqual({...unloaded.response,replayed:true})
    const work=(await preview(nextTrip)).work.filter((row:Work)=>row.sourceKind==='D4_RECONCILIATION')
    expect(work).toHaveLength(1)
    extras.successorDelivery=work[0].relatedId!
    extras.successorLine=work[0].sourceId
    await finance(work[0].relatedId!,work[0].sourceId)
    reads.original=await history(trip)
    expect(reads.original).toMatchObject({closure:{tripId:trip,status:'CLOSED_WITH_OPEN_CASES'},currentOpenWorkCount:0})
  } else if(phase==='day2-close'&&mixed) await close(nextTrip,delivery,sourceLine,'2026-11-24',false)
  else throw new Error('Unexpected W3D positive phase')
  phaseStatus='PASS'
  await save(phaseStatus)
  } finally {
    try {
      for(const isolated of contexts) await isolated.close()
    } finally {
      // Closing contexts settles pending read bodies; retain observations on
      // both success and assertion failure without resending any GET/POST.
      if(extras.closeUi) {
        await Promise.allSettled(closeReadTasks)
        await save(phaseStatus)
      }
    }
  }
})
