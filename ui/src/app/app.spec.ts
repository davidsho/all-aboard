import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { App } from './app';

describe('App', () => {
  let fixture: ComponentFixture<App>;
  let http: HttpTestingController;

  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [App],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(App);
  });

  function pageText(): string {
    fixture.detectChanges();
    return (fixture.nativeElement as HTMLElement).textContent ?? '';
  }

  it('shows the version', () => {
    http.expectOne('/api/version').flush({ version: '1.2.3' });

    expect(pageText()).toContain('Version 1.2.3');
  });

  it('says when the server cannot be reached', () => {
    http.expectOne('/api/version').error(new ProgressEvent('error'));

    expect(pageText()).toContain("Can't reach the server");
  });
});
